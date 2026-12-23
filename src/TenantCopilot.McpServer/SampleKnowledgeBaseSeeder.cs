using TenantCopilot.Core.Models;
using TenantCopilot.Core.Services;

namespace TenantCopilot.McpServer;

public static class SampleKnowledgeBaseSeeder
{
    public static async Task SeedAsync(
        RagService ragService,
        ITenantContextAccessor accessor,
        CancellationToken cancellationToken = default)
    {
        var previous = accessor.Current;
        accessor.Current = new TenantContext("acme-corp", "bootstrap", ["admin", "finance", "security"]);
        try
        {
            await ragService.IngestAsync(new IngestDocumentRequest(
                DocumentId: "runbook-quota",
                Title: "API Rate Limit & Quota Runbook",
                Source: "docs/runbooks/quota.md",
                AllowedRoles: ["*"],
                Tags: ["api", "operations"],
                Content: """
                    # Error ERR_QUOTA_429
                    When a tenant exceeds their monthly API quota or per-second burst limit,
                    requests return HTTP 429 with error code ERR_QUOTA_429.

                    ## Resolution
                    1. Check consumption using get_tenant_usage.
                    2. Enable exponential backoff with jitter.
                    3. Raise the tenant burst limit in the admin console or upgrade the tier.
                    """), cancellationToken);

            await ragService.IngestAsync(new IngestDocumentRequest(
                DocumentId: "finance-refund-policy",
                Title: "Enterprise Refund Policy 2026",
                Source: "docs/finance/refunds.md",
                AllowedRoles: ["finance", "admin"],
                Tags: ["finance", "refunds"],
                Content: """
                    # Refund Approval Thresholds
                    Invoice refunds under $5,000 (for example invoice INV-4421) require finance
                    manager approval within 2 business days.

                    Refunds between $5,000 and $25,000 require VP of Finance sign-off.
                    """), cancellationToken);

            await ragService.IngestAsync(new IngestDocumentRequest(
                DocumentId: "security-incident-sop",
                Title: "Security Incident SOP",
                Source: "docs/security/incident-sop.md",
                AllowedRoles: ["security", "admin"],
                Tags: ["security", "sop"],
                Content: """
                    # API Key Revocation & Escalation
                    1. Revoke compromised API keys via Human-in-the-Loop approval.
                    2. Escalate any suspected breach to Security On-Call within 15 minutes.
                    3. Retain audit logs for 90 days.
                    """), cancellationToken);
        }
        finally
        {
            accessor.Current = previous;
        }
    }
}
