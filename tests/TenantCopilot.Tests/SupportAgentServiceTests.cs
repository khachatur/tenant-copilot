using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Agents;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Rag;
using TenantCopilot.Core.Services;
using TenantCopilot.Tests.Fakes;

namespace TenantCopilot.Tests;

public sealed class SupportAgentServiceTests
{
    private static (
        SupportAgentService Agent,
        RagService Rag,
        InMemoryTenantOperationsStore Ops,
        InMemoryApprovalStore Approvals,
        TenantContextAccessor Accessor)
        BuildHarness(IChatClient chatClient, AgentOptions? agentOpts = null)
    {
        var ragOptions = Options.Create(new RagOptions());
        var aiOptions = Options.Create(new AiProviderOptions
        {
            Primary = new ProviderConfig { Provider = "Fake", Model = "fake-agent" }
        });
        var agentOptions = Options.Create(agentOpts ?? new AgentOptions());

        var accessor = new TenantContextAccessor();
        var tracker = new InMemoryUsageTracker();
        var ops = new InMemoryTenantOperationsStore();
        var approvals = new InMemoryApprovalStore();

        var rag = new RagService(
            new MarkdownAwareTextChunker(ragOptions),
            new DeterministicHashEmbeddingGenerator(ragOptions.Value.Embeddings.Dimensions),
            new InMemoryVectorStore(),
            chatClient,
            accessor,
            ragOptions,
            aiOptions);

        var agent = new SupportAgentService(
            chatClient,
            rag,
            ops,
            tracker,
            approvals,
            accessor,
            agentOptions,
            aiOptions,
            NullLogger<SupportAgentService>.Instance);

        return (agent, rag, ops, approvals, accessor);
    }

    [Fact]
    public async Task ReadOnlyTools_ExecuteInsideMultiStepLoopAndReturnAnswer()
    {
        var step = 0;
        var chat = new FakeChatClient((msgs, _, _) =>
        {
            step++;
            if (step == 1)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", AgentToolCatalog.GetInvoiceStatus, new Dictionary<string, object?> { ["invoiceId"] = "INV-4421" }),
                    new FunctionCallContent("c2", AgentToolCatalog.SearchKnowledgeBase, new Dictionary<string, object?> { ["query"] = "refund approval", ["topK"] = 2 })
                ])));
            }

            var toolResults = msgs.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).ToList();
            Assert.Equal(2, toolResults.Count);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Checked INV-4421 and policy.")) { ModelId = "fake-agent" });
        });

        var (agent, rag, _, _, accessor) = BuildHarness(chat);
        accessor.Current = new TenantContext("acme-corp", "analyst-1", ["finance"]);

        await rag.IngestAsync(new IngestDocumentRequest(
            Title: "Refund Policy",
            Content: "Refunds over $500 require finance approval.",
            DocumentId: "refund-policy",
            AllowedRoles: ["finance"]));

        var result = await agent.RunAsync(new AgentRunRequest("Check INV-4421 and refund approval policy."));

        Assert.Equal("Completed", result.Status);
        Assert.Equal(2, result.Iterations);
        Assert.Equal(2, result.ToolTraces.Count);
        Assert.All(result.ToolTraces, t => Assert.Equal("Executed", t.Outcome));
        Assert.Empty(result.PendingApprovals);
    }

    [Fact]
    public async Task LowValueRefund_AuthorizedFinanceExecutesImmediately()
    {
        var step = 0;
        var chat = new FakeChatClient((_, _, _) =>
        {
            step++;
            return Task.FromResult(step == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", AgentToolCatalog.IssueRefund, new Dictionary<string, object?>
                    {
                        ["invoiceId"] = "INV-4422",
                        ["amountUsd"] = 200m,
                        ["reason"] = "Minor SLA credit"
                    })
                ]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "Refund completed.")));
        });

        var (agent, _, ops, approvals, accessor) = BuildHarness(chat);
        accessor.Current = new TenantContext("acme-corp", "fin-1", ["finance"]);

        var result = await agent.RunAsync(new AgentRunRequest("Issue $200 refund for INV-4422"));

        Assert.Equal("Completed", result.Status);
        Assert.Single(result.ToolTraces);
        Assert.Equal("Executed", result.ToolTraces[0].Outcome);
        Assert.Empty(result.PendingApprovals);
        Assert.Empty(approvals.List("acme-corp"));

        var invoice = ops.GetInvoice("acme-corp", "INV-4422");
        Assert.NotNull(invoice);
        Assert.Equal(200m, invoice.RefundedAmountUsd);
        Assert.Equal("PartiallyRefunded", invoice.Status);
    }

    [Fact]
    public async Task HighValueRefund_InterruptsWithHitlPendingApproval_AndExecutesOnlyAfterApproval()
    {
        var step = 0;
        var chat = new FakeChatClient((_, _, _) =>
        {
            step++;
            return Task.FromResult(step == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", AgentToolCatalog.IssueRefund, new Dictionary<string, object?>
                    {
                        ["invoiceId"] = "INV-4421",
                        ["amountUsd"] = 1200m,
                        ["reason"] = "Duplicate billing"
                    })
                ]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "Paused for finance approval.")));
        });

        var (agent, _, ops, _, accessor) = BuildHarness(chat);
        accessor.Current = new TenantContext("acme-corp", "fin-1", ["finance"]);

        var run = await agent.RunAsync(new AgentRunRequest("Refund $1200 on INV-4421"));

        Assert.Equal("PendingApproval", run.Status);
        Assert.Single(run.PendingApprovals);
        Assert.Equal("PendingApproval", run.ToolTraces[0].Outcome);

        // Invoice must NOT be modified before human approval.
        var beforeApproval = ops.GetInvoice("acme-corp", "INV-4421")!;
        Assert.Equal(0m, beforeApproval.RefundedAmountUsd);
        Assert.Equal("Paid", beforeApproval.Status);

        var approvalId = run.PendingApprovals[0].ApprovalId;
        var approved = await agent.ApproveAsync(approvalId, "Confirmed duplicate charge.");

        Assert.Equal(ApprovalStatus.Approved, approved.Approval.Status);
        Assert.Equal("fin-1", approved.Approval.ReviewedByUserId);
        Assert.NotNull(approved.Approval.ExecutionResultJson);

        var afterApproval = ops.GetInvoice("acme-corp", "INV-4421")!;
        Assert.Equal(1200m, afterApproval.RefundedAmountUsd);
        Assert.Equal("Refunded", afterApproval.Status);

        // Second approve must fail (atomic idempotent transition prevents double refund).
        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ApproveAsync(approvalId));
    }

    [Fact]
    public async Task UnauthorizedRole_BlockedByDeterministicPolicy_CannotRefundOrApprove()
    {
        var step = 0;
        var chat = new FakeChatClient((_, _, _) =>
        {
            step++;
            return Task.FromResult(step == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", AgentToolCatalog.IssueRefund, new Dictionary<string, object?>
                    {
                        ["invoiceId"] = "INV-4421",
                        ["amountUsd"] = 600m,
                        ["reason"] = "Attempted refund"
                    })
                ]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "Blocked by policy.")));
        });

        var (agent, _, _, _, accessor) = BuildHarness(chat);

        // User role cannot trigger refund tool execution.
        accessor.Current = new TenantContext("acme-corp", "support-1", ["user"]);
        var blocked = await agent.RunAsync(new AgentRunRequest("Refund INV-4421"));
        Assert.Equal("BlockedByPolicy", blocked.ToolTraces[0].Outcome);
        Assert.Empty(blocked.PendingApprovals);

        // Finance creates a pending approval; user role cannot approve it.
        step = 0;
        accessor.Current = new TenantContext("acme-corp", "fin-1", ["finance"]);
        var pending = await agent.RunAsync(new AgentRunRequest("Refund INV-4421"));
        var approvalId = pending.PendingApprovals[0].ApprovalId;

        accessor.Current = new TenantContext("acme-corp", "support-1", ["user"]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => agent.ApproveAsync(approvalId));
    }

    [Fact]
    public async Task CrossTenantIsolation_CannotInspectRefundOrApproveOtherTenantData()
    {
        var step = 0;
        var chat = new FakeChatClient((_, _, _) =>
        {
            step++;
            return Task.FromResult(step == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", AgentToolCatalog.IssueRefund, new Dictionary<string, object?>
                    {
                        ["invoiceId"] = "INV-4421",
                        ["amountUsd"] = 1000m,
                        ["reason"] = "Cross-tenant test"
                    })
                ]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
        });

        var (agent, _, _, _, accessor) = BuildHarness(chat);

        accessor.Current = new TenantContext("acme-corp", "fin-1", ["finance"]);
        var acmePending = await agent.RunAsync(new AgentRunRequest("Refund INV-4421"));
        var approvalId = acmePending.PendingApprovals[0].ApprovalId;

        // Beta admin cannot see or approve Acme's pending approval or refund Acme's invoice.
        accessor.Current = new TenantContext("beta-inc", "beta-admin", ["admin", "finance"]);
        Assert.Empty(agent.ListApprovals());
        await Assert.ThrowsAsync<KeyNotFoundException>(() => agent.ApproveAsync(approvalId));

        step = 0;
        var crossTenantRun = await agent.RunAsync(new AgentRunRequest("Refund INV-4421"));
        Assert.Equal("ValidationFailed", crossTenantRun.ToolTraces[0].Outcome);
        Assert.Empty(crossTenantRun.PendingApprovals);
    }

    [Fact]
    public async Task ValidationGuardrails_RejectOverRefundAndUnknownToolNames()
    {
        var step = 0;
        var chat = new FakeChatClient((_, _, _) =>
        {
            step++;
            return Task.FromResult(step == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", AgentToolCatalog.IssueRefund, new Dictionary<string, object?>
                    {
                        ["invoiceId"] = "INV-4422",
                        ["amountUsd"] = 9999m,
                        ["reason"] = "Over-refund attempt"
                    }),
                    new FunctionCallContent("c2", "drop_production_database", new Dictionary<string, object?>())
                ]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "Handled safely.")));
        });

        var (agent, _, _, _, accessor) = BuildHarness(chat);
        accessor.Current = new TenantContext("acme-corp", "admin-1", ["admin"]);

        var result = await agent.RunAsync(new AgentRunRequest("Refund too much and drop db"));

        Assert.Equal("ValidationFailed", result.ToolTraces[0].Outcome);
        Assert.Equal("BlockedByPolicy", result.ToolTraces[1].Outcome);
        Assert.Empty(result.PendingApprovals);
    }

    [Fact]
    public async Task RevokeApiKey_RequiresHitlApproval_AndRejectLeavesKeyActive()
    {
        var step = 0;
        var chat = new FakeChatClient((_, _, _) =>
        {
            step++;
            return Task.FromResult(step == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", AgentToolCatalog.RevokeApiKey, new Dictionary<string, object?>
                    {
                        ["keyId"] = "key-prod-01",
                        ["reason"] = "Possible exposure"
                    })
                ]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "Awaiting security approval.")));
        });

        var (agent, _, ops, _, accessor) = BuildHarness(chat);
        accessor.Current = new TenantContext("acme-corp", "sec-1", ["security"]);

        var run = await agent.RunAsync(new AgentRunRequest("Revoke key-prod-01"));
        Assert.Equal("PendingApproval", run.Status);
        var approvalId = run.PendingApprovals[0].ApprovalId;

        var rejected = await agent.RejectAsync(approvalId, "False alarm, rotation not needed.");
        Assert.Equal(ApprovalStatus.Rejected, rejected.Approval.Status);

        var key = ops.GetApiKey("acme-corp", "key-prod-01")!;
        Assert.Equal("Active", key.Status);
    }

    [Fact]
    public async Task FourEyesPolicy_BlocksSelfApprovalWhenEnabled()
    {
        var step = 0;
        var chat = new FakeChatClient((_, _, _) =>
        {
            step++;
            return Task.FromResult(step == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", AgentToolCatalog.IssueRefund, new Dictionary<string, object?>
                    {
                        ["invoiceId"] = "INV-4421",
                        ["amountUsd"] = 700m,
                        ["reason"] = "Four-eyes test"
                    })
                ]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "Pending peer approval.")));
        });

        var (agent, _, ops, _, accessor) = BuildHarness(chat, new AgentOptions { EnforceFourEyesPolicy = true });

        accessor.Current = new TenantContext("acme-corp", "alice", ["finance"]);
        var run = await agent.RunAsync(new AgentRunRequest("Refund $700 on INV-4421"));
        var approvalId = run.PendingApprovals[0].ApprovalId;

        // Same user cannot approve their own request.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => agent.ApproveAsync(approvalId));

        // Second finance reviewer succeeds.
        accessor.Current = new TenantContext("acme-corp", "bob", ["finance"]);
        var approved = await agent.ApproveAsync(approvalId, "Peer verified.");
        Assert.Equal(ApprovalStatus.Approved, approved.Approval.Status);
        Assert.Equal(700m, ops.GetInvoice("acme-corp", "INV-4421")!.RefundedAmountUsd);
    }

    [Fact]
    public async Task BoundedLoop_StopsAtMaxToolIterations()
    {
        var chat = new FakeChatClient((_, _, _) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent($"loop-{Guid.NewGuid():N}", AgentToolCatalog.GetTenantUsage, new Dictionary<string, object?>())
            ]))));

        var (agent, _, _, _, accessor) = BuildHarness(chat, new AgentOptions { MaxToolIterations = 3 });
        accessor.Current = new TenantContext("acme-corp", "admin-1", ["admin"]);

        var result = await agent.RunAsync(new AgentRunRequest("Keep checking usage forever"));

        Assert.Equal("MaxIterationsReached", result.Status);
        Assert.Equal(3, result.Iterations);
        Assert.Equal(3, result.ToolTraces.Count);
    }
}
