using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using TenantCopilot.Core.Rag;

namespace TenantCopilot.Core.Agents;

/// <summary>
/// Canonical tool definitions and deterministic RBAC / argument helpers for the support agent.
/// Note: tenantId is intentionally NOT exposed as a tool parameter — tenant identity always
/// flows strictly from server-side <c>ITenantContextAccessor</c>.
/// </summary>
public static class AgentToolCatalog
{
    public const string SearchKnowledgeBase = "search_knowledge_base";
    public const string GetInvoiceStatus = "get_invoice_status";
    public const string GetTenantUsage = "get_tenant_usage";
    public const string IssueRefund = "issue_refund";
    public const string RevokeApiKey = "revoke_api_key";

    public static readonly IReadOnlyList<string> FinanceApproverRoles = ["finance", "admin"];
    public static readonly IReadOnlyList<string> SecurityApproverRoles = ["security", "admin"];

    public static IReadOnlyList<AITool> BuildToolDefinitions() =>
    [
        AIFunctionFactory.Create(
            [Description("Search the active tenant's authorized knowledge base documents using hybrid vector and BM25 search.")]
            ([Description("Natural-language query or exact error/invoice code to search for.")] string query,
             [Description("Optional maximum number of hits (1 to 10).")] int? topK = 3) => string.Empty,
            name: SearchKnowledgeBase),

        AIFunctionFactory.Create(
            [Description("Fetch the current payment and refund status of an invoice belonging to the active tenant.")]
            ([Description("Invoice identifier such as INV-4421.")] string invoiceId) => string.Empty,
            name: GetInvoiceStatus),

        AIFunctionFactory.Create(
            [Description("Retrieve token consumption, call counts, latency, and estimated USD cost for the active tenant.")]
            () => string.Empty,
            name: GetTenantUsage),

        AIFunctionFactory.Create(
            [Description("Issue a refund for a tenant invoice. Requires finance/admin role. High-value refunds pause for human approval.")]
            ([Description("Invoice identifier such as INV-4421.")] string invoiceId,
             [Description("Refund amount in USD (must be positive and within refundable balance).")] decimal amountUsd,
             [Description("Concise business reason for the refund.")] string reason) => string.Empty,
            name: IssueRefund),

        AIFunctionFactory.Create(
            [Description("Revoke an active API key belonging to the active tenant. Requires security/admin role and human approval by policy.")]
            ([Description("API key identifier such as key-prod-01.")] string keyId,
             [Description("Security reason for revoking the key.")] string reason) => string.Empty,
            name: RevokeApiKey)
    ];

    public static bool HasAnyRole(IReadOnlyCollection<string> callerRoles, IReadOnlyCollection<string> requiredRoles) =>
        RbacPolicy.IsAuthorized(requiredRoles, callerRoles);

    public static bool TryGetStringArg(IDictionary<string, object?>? args, string key, out string value)
    {
        value = string.Empty;
        if (args is null || !TryGetCaseInsensitive(args, key, out var raw) || raw is null)
        {
            return false;
        }

        value = raw switch
        {
            string s => s.Trim(),
            JsonElement { ValueKind: JsonValueKind.String } el => (el.GetString() ?? string.Empty).Trim(),
            JsonElement el => el.ToString().Trim(),
            _ => raw.ToString()?.Trim() ?? string.Empty
        };

        return !string.IsNullOrWhiteSpace(value);
    }

    public static bool TryGetIntArg(IDictionary<string, object?>? args, string key, out int value)
    {
        value = 0;
        if (args is null || !TryGetCaseInsensitive(args, key, out var raw) || raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case int i:
                value = i;
                return true;
            case long l when l is >= int.MinValue and <= int.MaxValue:
                value = (int)l;
                return true;
            case JsonElement { ValueKind: JsonValueKind.Number } el when el.TryGetInt32(out var j):
                value = j;
                return true;
            case JsonElement { ValueKind: JsonValueKind.String } el when int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s):
                value = s;
                return true;
            case string str when int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p):
                value = p;
                return true;
            default:
                return false;
        }
    }

    public static bool TryGetDecimalArg(IDictionary<string, object?>? args, string key, out decimal value)
    {
        value = 0m;
        if (args is null || !TryGetCaseInsensitive(args, key, out var raw) || raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case decimal m:
                value = m;
                return true;
            case int i:
                value = i;
                return true;
            case long l:
                value = l;
                return true;
            case double d when !double.IsNaN(d) && !double.IsInfinity(d):
                value = Convert.ToDecimal(d, CultureInfo.InvariantCulture);
                return true;
            case float f when !float.IsNaN(f) && !float.IsInfinity(f):
                value = Convert.ToDecimal(f, CultureInfo.InvariantCulture);
                return true;
            case JsonElement { ValueKind: JsonValueKind.Number } el when el.TryGetDecimal(out var j):
                value = j;
                return true;
            case JsonElement { ValueKind: JsonValueKind.String } el when decimal.TryParse(el.GetString(), NumberStyles.Number | NumberStyles.AllowCurrencySymbol, CultureInfo.InvariantCulture, out var s):
                value = s;
                return true;
            case string str when decimal.TryParse(str, NumberStyles.Number | NumberStyles.AllowCurrencySymbol, CultureInfo.InvariantCulture, out var p):
                value = p;
                return true;
            default:
                return false;
        }
    }

    private static bool TryGetCaseInsensitive(IDictionary<string, object?> args, string key, out object? value)
    {
        if (args.TryGetValue(key, out value))
        {
            return true;
        }

        foreach (var kvp in args)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = null;
        return false;
    }
}
