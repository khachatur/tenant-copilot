using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using TenantCopilot.Core.Agents;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Services;

namespace TenantCopilot.McpServer.Tools;

/// <summary>
/// Official MCP tool surface backed by TenantCopilot's multi-tenant RAG, RBAC, and HITL engines.
/// Security note: tenantId and userRoles are intentionally NOT exposed as tool arguments —
/// identity always flows from server-side <see cref="McpTenantContextScope"/>.
/// </summary>
[McpServerToolType]
public sealed class TenantCopilotMcpTools
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly McpTenantContextScope _tenantScope;
    private readonly RagService _ragService;
    private readonly ITenantOperationsStore _operationsStore;
    private readonly IApprovalStore _approvalStore;
    private readonly IUsageTracker _usageTracker;
    private readonly SupportAgentService _agentService;
    private readonly IOptions<AgentOptions> _agentOptions;

    public TenantCopilotMcpTools(
        McpTenantContextScope tenantScope,
        RagService ragService,
        ITenantOperationsStore operationsStore,
        IApprovalStore approvalStore,
        IUsageTracker usageTracker,
        SupportAgentService agentService,
        IOptions<AgentOptions> agentOptions)
    {
        _tenantScope = tenantScope;
        _ragService = ragService;
        _operationsStore = operationsStore;
        _approvalStore = approvalStore;
        _usageTracker = usageTracker;
        _agentService = agentService;
        _agentOptions = agentOptions;
    }

    [McpServerTool(Name = "search_knowledge_base")]
    [Description("Search the active tenant's authorized knowledge base documents using hybrid vector and BM25 search.")]
    public Task<string> SearchKnowledgeBaseAsync(
        [Description("Natural-language query or exact error/invoice identifier (e.g., ERR_QUOTA_429, INV-4421).")] string query,
        [Description("Maximum number of results to return (1 to 10).")] int topK = 5,
        [Description("Optional source path prefix filter (e.g., docs/finance/).")] string? sourcePrefix = null,
        CancellationToken cancellationToken = default) =>
        _tenantScope.ExecuteAsync(async _ =>
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return ToJson(new { status = "validation_failed", error = "Query is required." });
            }

            var response = await _ragService.SearchAsync(
                new RagSearchRequest(query, Math.Clamp(topK, 1, 10), SourcePrefix: sourcePrefix),
                cancellationToken);

            return ToJson(response);
        });

    [McpServerTool(Name = "query_knowledge_base")]
    [Description("Answer a question strictly grounded in the active tenant's authorized documents with verified [n] citations.")]
    public Task<string> QueryKnowledgeBaseAsync(
        [Description("Customer or operator question to answer.")] string question,
        [Description("Maximum number of retrieved context chunks (1 to 10).")] int topK = 5,
        CancellationToken cancellationToken = default) =>
        _tenantScope.ExecuteAsync(async _ =>
        {
            if (string.IsNullOrWhiteSpace(question))
            {
                return ToJson(new { status = "validation_failed", error = "Question is required." });
            }

            var response = await _ragService.QueryAsync(
                new RagQueryRequest(question, Math.Clamp(topK, 1, 10)),
                cancellationToken);

            return ToJson(response);
        });

    [McpServerTool(Name = "get_invoice_status")]
    [Description("Fetch payment and refund status for an invoice belonging to the active tenant.")]
    public string GetInvoiceStatus(
        [Description("Invoice identifier such as INV-4421.")] string invoiceId) =>
        _tenantScope.Execute(tenant =>
        {
            if (string.IsNullOrWhiteSpace(invoiceId))
            {
                return ToJson(new { status = "validation_failed", error = "invoiceId is required." });
            }

            var invoice = _operationsStore.GetInvoice(tenant.TenantId, invoiceId);
            return invoice is null
                ? ToJson(new { status = "not_found", error = $"Invoice '{invoiceId}' was not found for this tenant." })
                : ToJson(new { status = "ok", invoice });
        });

    [McpServerTool(Name = "request_refund")]
    [Description("Request a refund for a tenant invoice. Requires finance/admin role; refunds at or above the HITL threshold pause for human approval.")]
    public string RequestRefund(
        [Description("Invoice identifier such as INV-4421.")] string invoiceId,
        [Description("Refund amount in USD.")] decimal amountUsd,
        [Description("Business reason for the refund.")] string reason) =>
        _tenantScope.Execute(tenant =>
        {
            if (!AgentToolCatalog.HasAnyRole(tenant.Roles, AgentToolCatalog.FinanceApproverRoles))
            {
                return ToJson(new
                {
                    status = "blocked_by_policy",
                    error = "Requesting refunds requires 'finance' or 'admin' role.",
                    requiredRoles = AgentToolCatalog.FinanceApproverRoles
                });
            }

            if (string.IsNullOrWhiteSpace(invoiceId) || amountUsd <= 0m)
            {
                return ToJson(new
                {
                    status = "validation_failed",
                    error = "Valid invoiceId and positive amountUsd are required."
                });
            }

            var opts = _agentOptions.Value;
            if (amountUsd > opts.MaxRefundAmountUsd)
            {
                return ToJson(new
                {
                    status = "validation_failed",
                    error = $"Refund amount exceeds maximum allowed single refund (${opts.MaxRefundAmountUsd:F2})."
                });
            }

            var invoice = _operationsStore.GetInvoice(tenant.TenantId, invoiceId);
            if (invoice is null)
            {
                return ToJson(new { status = "not_found", error = $"Invoice '{invoiceId}' was not found for this tenant." });
            }

            var remaining = invoice.AmountUsd - invoice.RefundedAmountUsd;
            if (amountUsd > remaining)
            {
                return ToJson(new
                {
                    status = "validation_failed",
                    error = $"Refund amount ${amountUsd:F2} exceeds remaining balance ${remaining:F2}."
                });
            }

            var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "Customer refund request" : reason.Trim();

            if (amountUsd >= opts.HitlRefundThresholdUsd)
            {
                var now = DateTimeOffset.UtcNow;
                var approval = _approvalStore.Create(new PendingApprovalAction(
                    ApprovalId: $"apr-{Guid.NewGuid():N}"[..12],
                    TenantId: tenant.TenantId,
                    RequestedByUserId: tenant.UserId,
                    ToolName: AgentToolCatalog.IssueRefund,
                    Arguments: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["invoiceId"] = invoice.InvoiceId,
                        ["amountUsd"] = amountUsd.ToString("F2", CultureInfo.InvariantCulture),
                        ["reason"] = normalizedReason
                    },
                    Reason: $"Refund of ${amountUsd:F2} on {invoice.InvoiceId} meets/exceeds HITL threshold (${opts.HitlRefundThresholdUsd:F2}).",
                    RequiredApproverRoles: AgentToolCatalog.FinanceApproverRoles,
                    Status: ApprovalStatus.Pending,
                    CreatedAtUtc: now,
                    ExpiresAtUtc: now.AddMinutes(Math.Max(1, opts.ApprovalExpiryMinutes))));

                return ToJson(new
                {
                    status = "pending_human_approval",
                    approvalId = approval.ApprovalId,
                    requiredRoles = approval.RequiredApproverRoles,
                    message = approval.Reason
                });
            }

            var receipt = _operationsStore.ApplyRefund(tenant.TenantId, invoice.InvoiceId, amountUsd, normalizedReason, tenant.UserId);
            return ToJson(new { status = "executed", receipt });
        });

    [McpServerTool(Name = "request_api_key_revocation")]
    [Description("Request revocation of an active API key for the active tenant. Requires security/admin role and HITL approval by policy.")]
    public string RequestApiKeyRevocation(
        [Description("API key identifier such as key-prod-01.")] string keyId,
        [Description("Security reason for revoking the key.")] string reason) =>
        _tenantScope.Execute(tenant =>
        {
            if (!AgentToolCatalog.HasAnyRole(tenant.Roles, AgentToolCatalog.SecurityApproverRoles))
            {
                return ToJson(new
                {
                    status = "blocked_by_policy",
                    error = "Revoking API keys requires 'security' or 'admin' role.",
                    requiredRoles = AgentToolCatalog.SecurityApproverRoles
                });
            }

            var apiKey = _operationsStore.GetApiKey(tenant.TenantId, keyId);
            if (apiKey is null)
            {
                return ToJson(new { status = "not_found", error = $"API key '{keyId}' was not found for this tenant." });
            }

            if (string.Equals(apiKey.Status, "Revoked", StringComparison.OrdinalIgnoreCase))
            {
                return ToJson(new { status = "validation_failed", error = $"API key '{apiKey.KeyId}' is already revoked." });
            }

            var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "Security revocation request" : reason.Trim();
            var opts = _agentOptions.Value;

            if (opts.RequireApprovalForKeyRevocation)
            {
                var now = DateTimeOffset.UtcNow;
                var approval = _approvalStore.Create(new PendingApprovalAction(
                    ApprovalId: $"apr-{Guid.NewGuid():N}"[..12],
                    TenantId: tenant.TenantId,
                    RequestedByUserId: tenant.UserId,
                    ToolName: AgentToolCatalog.RevokeApiKey,
                    Arguments: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["keyId"] = apiKey.KeyId,
                        ["reason"] = normalizedReason
                    },
                    Reason: $"API key revocation for '{apiKey.KeyId}' requires security/admin approval.",
                    RequiredApproverRoles: AgentToolCatalog.SecurityApproverRoles,
                    Status: ApprovalStatus.Pending,
                    CreatedAtUtc: now,
                    ExpiresAtUtc: now.AddMinutes(Math.Max(1, opts.ApprovalExpiryMinutes))));

                return ToJson(new
                {
                    status = "pending_human_approval",
                    approvalId = approval.ApprovalId,
                    requiredRoles = approval.RequiredApproverRoles,
                    message = approval.Reason
                });
            }

            var receipt = _operationsStore.RevokeApiKey(tenant.TenantId, apiKey.KeyId, normalizedReason, tenant.UserId);
            return ToJson(new { status = "executed", receipt });
        });

    [McpServerTool(Name = "list_pending_approvals")]
    [Description("List Human-in-the-Loop approvals for the active tenant, optionally filtered by status (Pending, Approved, Rejected, Expired).")]
    public string ListPendingApprovals(
        [Description("Optional approval status filter.")] string? status = null) =>
        _tenantScope.Execute(_ =>
        {
            ApprovalStatus? parsed = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<ApprovalStatus>(status.Trim(), ignoreCase: true, out var statusValue))
                {
                    return ToJson(new { status = "validation_failed", error = $"Invalid status '{status}'." });
                }

                parsed = statusValue;
            }

            var approvals = _agentService.ListApprovals(parsed);
            return ToJson(new { status = "ok", count = approvals.Count, approvals });
        });

    [McpServerTool(Name = "decide_approval")]
    [Description("Approve or reject a pending Human-in-the-Loop action for the active tenant with atomic RBAC enforcement.")]
    public Task<string> DecideApprovalAsync(
        [Description("Approval identifier such as apr-12345678.")] string approvalId,
        [Description("Decision: 'approve' or 'reject'.")] string decision,
        [Description("Optional reviewer comment explaining the decision.")] string? comment = null,
        CancellationToken cancellationToken = default) =>
        _tenantScope.ExecuteAsync(async _ =>
        {
            if (string.IsNullOrWhiteSpace(approvalId))
            {
                return ToJson(new { status = "validation_failed", error = "approvalId is required." });
            }

            try
            {
                var normalizedDecision = decision?.Trim().ToLowerInvariant();
                if (normalizedDecision == "approve")
                {
                    var result = await _agentService.ApproveAsync(approvalId, comment, cancellationToken);
                    return ToJson(new { status = "approved", result.Approval, result.ExecutionSummary });
                }

                if (normalizedDecision == "reject")
                {
                    var result = await _agentService.RejectAsync(approvalId, comment, cancellationToken);
                    return ToJson(new { status = "rejected", result.Approval, result.ExecutionSummary });
                }

                return ToJson(new { status = "validation_failed", error = "Decision must be 'approve' or 'reject'." });
            }
            catch (KeyNotFoundException ex)
            {
                return ToJson(new { status = "not_found", error = ex.Message });
            }
            catch (UnauthorizedAccessException ex)
            {
                return ToJson(new { status = "forbidden", error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ToJson(new { status = "conflict", error = ex.Message });
            }
        });

    [McpServerTool(Name = "get_tenant_usage")]
    [Description("Retrieve token consumption, call count, latency, and estimated USD cost for the active tenant.")]
    public string GetTenantUsage() =>
        _tenantScope.Execute(tenant => ToJson(_usageTracker.GetSummary(tenant.TenantId)));

    private static string ToJson(object value) =>
        JsonSerializer.Serialize(value, JsonOptions);
}
