using System.Collections.Concurrent;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Rag;

namespace TenantCopilot.Core.Agents;

public interface IApprovalStore
{
    PendingApprovalAction Create(PendingApprovalAction action);

    PendingApprovalAction? Get(string tenantId, string approvalId);

    IReadOnlyList<PendingApprovalAction> List(string tenantId, ApprovalStatus? status = null);

    bool TryTransition(
        string tenantId,
        string approvalId,
        Func<PendingApprovalAction, PendingApprovalAction> transition,
        out PendingApprovalAction? updated,
        out string? failureReason);
}

/// <summary>
/// Thread-safe, strictly tenant-scoped Human-in-the-Loop approval store.
/// Uses per-approval locks so concurrent approve/reject attempts can never execute twice.
/// </summary>
public sealed class InMemoryApprovalStore : IApprovalStore
{
    private readonly ConcurrentDictionary<string, PendingApprovalAction> _approvals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, object> _locks = new(StringComparer.Ordinal);

    public PendingApprovalAction Create(PendingApprovalAction action)
    {
        RbacPolicy.ValidateTenantId(action.TenantId);
        _approvals[action.ApprovalId] = action;
        return action;
    }

    public PendingApprovalAction? Get(string tenantId, string approvalId)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        if (string.IsNullOrWhiteSpace(approvalId))
        {
            return null;
        }

        if (!_approvals.TryGetValue(approvalId.Trim(), out var item))
        {
            return null;
        }

        if (!string.Equals(item.TenantId, tenantId, StringComparison.Ordinal))
        {
            return null;
        }

        return RefreshExpiryIfNeeded(item);
    }

    public IReadOnlyList<PendingApprovalAction> List(string tenantId, ApprovalStatus? status = null)
    {
        RbacPolicy.ValidateTenantId(tenantId);

        var items = _approvals.Values
            .Where(a => string.Equals(a.TenantId, tenantId, StringComparison.Ordinal))
            .Select(RefreshExpiryIfNeeded);

        if (status.HasValue)
        {
            items = items.Where(a => a.Status == status.Value);
        }

        return items
            .OrderByDescending(a => a.CreatedAtUtc)
            .ToList();
    }

    public bool TryTransition(
        string tenantId,
        string approvalId,
        Func<PendingApprovalAction, PendingApprovalAction> transition,
        out PendingApprovalAction? updated,
        out string? failureReason)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        updated = null;
        failureReason = null;

        if (string.IsNullOrWhiteSpace(approvalId))
        {
            failureReason = "Approval ID is required.";
            return false;
        }

        var trimmedId = approvalId.Trim();
        var gate = _locks.GetOrAdd(trimmedId, _ => new object());

        lock (gate)
        {
            if (!_approvals.TryGetValue(trimmedId, out var existing) ||
                !string.Equals(existing.TenantId, tenantId, StringComparison.Ordinal))
            {
                failureReason = "NotFound";
                return false;
            }

            existing = RefreshExpiryIfNeeded(existing);
            if (existing.Status != ApprovalStatus.Pending)
            {
                updated = existing;
                failureReason = $"Approval '{trimmedId}' is already in status '{existing.Status}'.";
                return false;
            }

            var next = transition(existing);
            _approvals[trimmedId] = next;
            updated = next;
            return true;
        }
    }

    private PendingApprovalAction RefreshExpiryIfNeeded(PendingApprovalAction item)
    {
        if (item.Status == ApprovalStatus.Pending && item.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            var expired = item with { Status = ApprovalStatus.Expired };
            _approvals[item.ApprovalId] = expired;
            return expired;
        }

        return item;
    }
}
