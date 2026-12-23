using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Services;

namespace TenantCopilot.McpServer.Resources;

[McpServerResourceType]
public sealed class TenantCopilotMcpResources
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly McpTenantContextScope _tenantScope;
    private readonly RagService _ragService;
    private readonly SupportAgentService _agentService;
    private readonly IOptions<AgentOptions> _agentOptions;

    public TenantCopilotMcpResources(
        McpTenantContextScope tenantScope,
        RagService ragService,
        SupportAgentService agentService,
        IOptions<AgentOptions> agentOptions)
    {
        _tenantScope = tenantScope;
        _ragService = ragService;
        _agentService = agentService;
        _agentOptions = agentOptions;
    }

    [McpServerResource(UriTemplate = "tenantcopilot://tenant/profile", Name = "tenant_profile", MimeType = "application/json")]
    [Description("Server-pinned tenant identity, effective RBAC roles, and HITL policy thresholds.")]
    public string GetTenantProfile() =>
        _tenantScope.Execute(tenant =>
        {
            var opts = _agentOptions.Value;
            return JsonSerializer.Serialize(new
            {
                tenantId = tenant.TenantId,
                userId = tenant.UserId,
                effectiveRoles = tenant.Roles,
                hitlRefundThresholdUsd = opts.HitlRefundThresholdUsd,
                maxRefundAmountUsd = opts.MaxRefundAmountUsd,
                requireApprovalForKeyRevocation = opts.RequireApprovalForKeyRevocation,
                enforceFourEyesPolicy = opts.EnforceFourEyesPolicy
            }, JsonOptions);
        });

    [McpServerResource(UriTemplate = "tenantcopilot://tenant/documents", Name = "tenant_documents", MimeType = "application/json")]
    [Description("List of knowledge base documents authorized for the active tenant and role set.")]
    public Task<string> GetTenantDocumentsAsync(CancellationToken cancellationToken = default) =>
        _tenantScope.ExecuteAsync(async _ =>
        {
            var docs = await _ragService.ListDocumentsAsync(cancellationToken);
            return JsonSerializer.Serialize(docs, JsonOptions);
        });

    [McpServerResource(UriTemplate = "tenantcopilot://tenant/approvals/pending", Name = "tenant_pending_approvals", MimeType = "application/json")]
    [Description("Pending Human-in-the-Loop approval actions awaiting review for the active tenant.")]
    public string GetPendingApprovals() =>
        _tenantScope.Execute(_ =>
        {
            var pending = _agentService.ListApprovals(ApprovalStatus.Pending);
            return JsonSerializer.Serialize(pending, JsonOptions);
        });
}
