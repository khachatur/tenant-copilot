using System.Collections.Concurrent;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Rag;

namespace TenantCopilot.Core.Agents;

public interface ITenantOperationsStore
{
    TenantInvoice? GetInvoice(string tenantId, string invoiceId);

    IReadOnlyList<TenantInvoice> ListInvoices(string tenantId);

    RefundExecutionReceipt ApplyRefund(
        string tenantId,
        string invoiceId,
        decimal amountUsd,
        string reason,
        string executedByUserId);

    TenantApiKey? GetApiKey(string tenantId, string keyId);

    IReadOnlyList<TenantApiKey> ListApiKeys(string tenantId);

    KeyRevocationReceipt RevokeApiKey(
        string tenantId,
        string keyId,
        string reason,
        string executedByUserId);
}

/// <summary>
/// Thread-safe multi-tenant in-memory operations store with per-entity locking
/// to prevent concurrent over-refunds or duplicate key revocations.
/// </summary>
public sealed class InMemoryTenantOperationsStore : ITenantOperationsStore
{
    private readonly ConcurrentDictionary<EntityKey, TenantInvoice> _invoices = new();
    private readonly ConcurrentDictionary<EntityKey, TenantApiKey> _apiKeys = new();
    private readonly ConcurrentDictionary<EntityKey, object> _entityLocks = new();

    public InMemoryTenantOperationsStore()
    {
        SeedDefaultData();
    }

    public void SeedInvoice(TenantInvoice invoice)
    {
        RbacPolicy.ValidateTenantId(invoice.TenantId);
        var key = CreateKey(invoice.TenantId, invoice.InvoiceId);
        _invoices[key] = invoice with { InvoiceId = invoice.InvoiceId.Trim().ToUpperInvariant() };
    }

    public void SeedApiKey(TenantApiKey apiKey)
    {
        RbacPolicy.ValidateTenantId(apiKey.TenantId);
        var key = CreateKey(apiKey.TenantId, apiKey.KeyId);
        _apiKeys[key] = apiKey with { KeyId = apiKey.KeyId.Trim() };
    }

    public TenantInvoice? GetInvoice(string tenantId, string invoiceId)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        if (string.IsNullOrWhiteSpace(invoiceId))
        {
            return null;
        }

        return _invoices.TryGetValue(CreateKey(tenantId, invoiceId), out var invoice) ? invoice : null;
    }

    public IReadOnlyList<TenantInvoice> ListInvoices(string tenantId)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        return _invoices.Values
            .Where(i => string.Equals(i.TenantId, tenantId, StringComparison.Ordinal))
            .OrderByDescending(i => i.IssuedAtUtc)
            .ToList();
    }

    public RefundExecutionReceipt ApplyRefund(
        string tenantId,
        string invoiceId,
        decimal amountUsd,
        string reason,
        string executedByUserId)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        if (amountUsd <= 0m)
        {
            throw new InvalidOperationException("Refund amount must be greater than zero.");
        }

        var key = CreateKey(tenantId, invoiceId);
        var gate = _entityLocks.GetOrAdd(key, _ => new object());

        lock (gate)
        {
            if (!_invoices.TryGetValue(key, out var invoice))
            {
                throw new KeyNotFoundException($"Invoice '{invoiceId}' was not found for this tenant.");
            }

            var remaining = invoice.AmountUsd - invoice.RefundedAmountUsd;
            if (amountUsd > remaining)
            {
                throw new InvalidOperationException(
                    $"Refund amount ${amountUsd:F2} exceeds remaining refundable balance ${remaining:F2} for invoice '{invoice.InvoiceId}'.");
            }

            var newRefunded = Math.Round(invoice.RefundedAmountUsd + amountUsd, 2);
            var newStatus = newRefunded >= invoice.AmountUsd ? "Refunded" : "PartiallyRefunded";

            _invoices[key] = invoice with
            {
                RefundedAmountUsd = newRefunded,
                Status = newStatus
            };

            return new RefundExecutionReceipt(
                RefundId: $"ref-{Guid.NewGuid():N}"[..12],
                TenantId: tenantId,
                InvoiceId: invoice.InvoiceId,
                RefundedAmountUsd: Math.Round(amountUsd, 2),
                NewInvoiceStatus: newStatus,
                Reason: string.IsNullOrWhiteSpace(reason) ? "Customer refund request" : reason.Trim(),
                ExecutedByUserId: executedByUserId,
                ExecutedAtUtc: DateTimeOffset.UtcNow);
        }
    }

    public TenantApiKey? GetApiKey(string tenantId, string keyId)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        if (string.IsNullOrWhiteSpace(keyId))
        {
            return null;
        }

        return _apiKeys.TryGetValue(CreateKey(tenantId, keyId), out var apiKey) ? apiKey : null;
    }

    public IReadOnlyList<TenantApiKey> ListApiKeys(string tenantId)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        return _apiKeys.Values
            .Where(k => string.Equals(k.TenantId, tenantId, StringComparison.Ordinal))
            .OrderByDescending(k => k.CreatedAtUtc)
            .ToList();
    }

    public KeyRevocationReceipt RevokeApiKey(
        string tenantId,
        string keyId,
        string reason,
        string executedByUserId)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        var key = CreateKey(tenantId, keyId);
        var gate = _entityLocks.GetOrAdd(key, _ => new object());

        lock (gate)
        {
            if (!_apiKeys.TryGetValue(key, out var apiKey))
            {
                throw new KeyNotFoundException($"API key '{keyId}' was not found for this tenant.");
            }

            if (string.Equals(apiKey.Status, "Revoked", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"API key '{apiKey.KeyId}' is already revoked.");
            }

            var now = DateTimeOffset.UtcNow;
            _apiKeys[key] = apiKey with
            {
                Status = "Revoked",
                RevokedAtUtc = now
            };

            return new KeyRevocationReceipt(
                TenantId: tenantId,
                KeyId: apiKey.KeyId,
                NewStatus: "Revoked",
                Reason: string.IsNullOrWhiteSpace(reason) ? "Security revocation request" : reason.Trim(),
                ExecutedByUserId: executedByUserId,
                ExecutedAtUtc: now);
        }
    }

    private void SeedDefaultData()
    {
        var now = DateTimeOffset.UtcNow;

        SeedInvoice(new TenantInvoice("INV-4421", "acme-corp", "Northwind Labs", 1200.00m, "Paid", 0m, now.AddDays(-12)));
        SeedInvoice(new TenantInvoice("INV-4422", "acme-corp", "Contoso Retail", 250.00m, "Paid", 0m, now.AddDays(-6)));
        SeedInvoice(new TenantInvoice("INV-9001", "acme-corp", "Fabrikam Cloud", 8500.00m, "Paid", 0m, now.AddDays(-3)));
        SeedApiKey(new TenantApiKey("key-prod-01", "acme-corp", "Production Gateway Key", "Active", now.AddDays(-45)));
        SeedApiKey(new TenantApiKey("key-ci-02", "acme-corp", "CI Pipeline Token", "Active", now.AddDays(-20)));

        SeedInvoice(new TenantInvoice("INV-5500", "beta-inc", "Beta Enterprise", 450.00m, "Paid", 0m, now.AddDays(-8)));
        SeedApiKey(new TenantApiKey("key-beta-01", "beta-inc", "Beta Webhook Key", "Active", now.AddDays(-30)));
    }

    private static EntityKey CreateKey(string tenantId, string entityId) =>
        new(tenantId.Trim(), entityId.Trim().ToUpperInvariant());

    private readonly record struct EntityKey(string TenantId, string EntityId);
}
