using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using TenantCopilot.Core.Models;

namespace TenantCopilot.Tests;

public sealed class AgentApiIntegrationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public AgentApiIntegrationTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Health_IncludesAgentMetadata()
    {
        var response = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"agentMaxIterations\":5", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"hitlRefundThresholdUsd\":500", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"primaryProvider\":\"Mock\"", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DemoAgentRefundFlow_PausesForHitl_EnforcesRbacAndTenantIsolation_AndExecutesOnce()
    {
        // 1. Run Demo Agent for high-value refund on acme-corp INV-4421 ($1,200)
        using var runReq = CreateRequest(
            HttpMethod.Post,
            "/api/agent/run",
            "acme-corp",
            "analyst-1",
            "finance",
            new AgentRunRequest("Please inspect invoice INV-4421 and issue a $1,200 refund for duplicate billing."));

        var runResp = await _client.SendAsync(runReq);
        Assert.Equal(HttpStatusCode.OK, runResp.StatusCode);

        var run = await runResp.Content.ReadFromJsonAsync<AgentRunResponse>();
        Assert.NotNull(run);
        Assert.Equal("PendingApproval", run.Status);
        Assert.Equal(2, run.ToolTraces.Count);
        Assert.Equal("get_invoice_status", run.ToolTraces[0].ToolName);
        Assert.Equal("issue_refund", run.ToolTraces[1].ToolName);
        Assert.Equal("PendingApproval", run.ToolTraces[1].Outcome);
        Assert.Single(run.PendingApprovals);

        var approvalId = run.PendingApprovals[0].ApprovalId;

        // 2. Unauthorized role in SAME tenant gets 403 Forbidden
        using (var forbiddenApprove = CreateRequest(
                   HttpMethod.Post,
                   $"/api/agent/approvals/{approvalId}/approve",
                   "acme-corp",
                   "support-1",
                   "user",
                   new ApprovalDecisionRequest("Trying to approve")))
        {
            var resp = await _client.SendAsync(forbiddenApprove);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 3. Admin in DIFFERENT tenant gets 404 NotFound (no existence leak)
        using (var crossTenantApprove = CreateRequest(
                   HttpMethod.Post,
                   $"/api/agent/approvals/{approvalId}/approve",
                   "beta-inc",
                   "beta-admin",
                   "admin,finance",
                   new ApprovalDecisionRequest("Cross-tenant attempt")))
        {
            var resp = await _client.SendAsync(crossTenantApprove);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // 4. Authorized finance role approves and refunds invoice
        using (var approveReq = CreateRequest(
                   HttpMethod.Post,
                   $"/api/agent/approvals/{approvalId}/approve",
                   "acme-corp",
                   "cfo-1",
                   "finance",
                   new ApprovalDecisionRequest("Verified duplicate invoice.")))
        {
            var resp = await _client.SendAsync(approveReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var decision = await resp.Content.ReadFromJsonAsync<ApprovalDecisionResponse>();
            Assert.NotNull(decision);
            Assert.Equal(ApprovalStatus.Approved, decision.Approval.Status);
        }

        // 5. Invoice now reflects Refunded status
        using (var invReq = CreateRequest(HttpMethod.Get, "/api/agent/invoices/INV-4421", "acme-corp", "analyst-1", "finance"))
        {
            var invoice = await (await _client.SendAsync(invReq)).Content.ReadFromJsonAsync<TenantInvoice>();
            Assert.NotNull(invoice);
            Assert.Equal("Refunded", invoice.Status);
            Assert.Equal(1200.00m, invoice.RefundedAmountUsd);
        }

        // 6. Replay approve returns 409 Conflict
        using (var replayApprove = CreateRequest(
                   HttpMethod.Post,
                   $"/api/agent/approvals/{approvalId}/approve",
                   "acme-corp",
                   "cfo-1",
                   "finance"))
        {
            var resp = await _client.SendAsync(replayApprove);
            Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        }
    }

    [Fact]
    public async Task KeyRevocationRejectFlow_AndApiKeyEndpointRbac()
    {
        // User role cannot list tenant API keys
        using (var forbiddenKeys = CreateRequest(HttpMethod.Get, "/api/agent/api-keys", "acme-corp", "rep-1", "user"))
        {
            var resp = await _client.SendAsync(forbiddenKeys);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // Security role triggers key revocation -> pauses for HITL approval
        using var runReq = CreateRequest(
            HttpMethod.Post,
            "/api/agent/run",
            "acme-corp",
            "sec-1",
            "security",
            new AgentRunRequest("Please revoke API key key-prod-01 due to alert."));

        var run = await (await _client.SendAsync(runReq)).Content.ReadFromJsonAsync<AgentRunResponse>();
        Assert.NotNull(run);
        Assert.Equal("PendingApproval", run.Status);
        var approvalId = run.PendingApprovals[0].ApprovalId;

        // Reject leaves key Active
        using (var rejectReq = CreateRequest(
                   HttpMethod.Post,
                   $"/api/agent/approvals/{approvalId}/reject",
                   "acme-corp",
                   "sec-lead",
                   "security",
                   new ApprovalDecisionRequest("False positive alert.")))
        {
            var resp = await _client.SendAsync(rejectReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var decision = await resp.Content.ReadFromJsonAsync<ApprovalDecisionResponse>();
            Assert.NotNull(decision);
            Assert.Equal(ApprovalStatus.Rejected, decision.Approval.Status);
        }

        using (var keysReq = CreateRequest(HttpMethod.Get, "/api/agent/api-keys", "acme-corp", "sec-1", "security"))
        {
            var keys = await (await _client.SendAsync(keysReq)).Content.ReadFromJsonAsync<List<TenantApiKey>>();
            Assert.NotNull(keys);
            Assert.Contains(keys, k => k.KeyId == "key-prod-01" && k.Status == "Active");
        }
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string url,
        string tenantId,
        string userId,
        string roles,
        object? payload = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Tenant-Id", tenantId);
        req.Headers.Add("X-User-Id", userId);
        req.Headers.Add("X-User-Roles", roles);

        if (payload is not null)
        {
            req.Content = JsonContent.Create(payload);
        }

        return req;
    }
}
