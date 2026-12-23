using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Agents;
using TenantCopilot.Core.Guardrails;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Observability;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Prompts;
using TenantCopilot.Core.Rag;

namespace TenantCopilot.Core.Services;

/// <summary>
/// Bounded multi-step tool-calling agent enforcing:
/// - Server-side tenant isolation (tenantId is never exposed as an LLM tool argument).
/// - Deterministic RBAC and business-rule validation BEFORE any side effect.
/// - Human-in-the-Loop (HITL) approval pauses for high-risk mutations.
/// - Atomic, race-free approval execution and rejection.
/// </summary>
public sealed class SupportAgentService
{
    public const string BlockedByGuardrailModel = "blocked (prompt-injection-guardrail)";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IChatClient _chatClient;
    private readonly RagService _ragService;
    private readonly ITenantOperationsStore _operationsStore;
    private readonly IUsageTracker _usageTracker;
    private readonly IApprovalStore _approvalStore;
    private readonly ITenantContextAccessor _tenantAccessor;
    private readonly IOptions<AgentOptions> _agentOptions;
    private readonly IOptions<AiProviderOptions> _aiOptions;
    private readonly ILogger<SupportAgentService> _logger;
    private readonly IPromptInjectionGuard _promptGuard;
    private readonly GuardrailOptions _guardrailOptions;

    public SupportAgentService(
        IChatClient chatClient,
        RagService ragService,
        ITenantOperationsStore operationsStore,
        IUsageTracker usageTracker,
        IApprovalStore approvalStore,
        ITenantContextAccessor tenantAccessor,
        IOptions<AgentOptions> agentOptions,
        IOptions<AiProviderOptions> aiOptions,
        ILogger<SupportAgentService> logger,
        IPromptInjectionGuard? promptGuard = null,
        IOptions<GuardrailOptions>? guardrailOptions = null)
    {
        _chatClient = chatClient;
        _ragService = ragService;
        _operationsStore = operationsStore;
        _usageTracker = usageTracker;
        _approvalStore = approvalStore;
        _tenantAccessor = tenantAccessor;
        _agentOptions = agentOptions;
        _aiOptions = aiOptions;
        _logger = logger;
        _promptGuard = promptGuard ?? new PromptInjectionGuard();
        _guardrailOptions = guardrailOptions?.Value ?? new GuardrailOptions();
    }

    public async Task<AgentRunResponse> RunAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        using var activity = TenantCopilotTelemetry.ActivitySource.StartActivity("agent.run");
        activity?.SetTag("tenant.id", tenant.TenantId);
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);
        if (string.IsNullOrWhiteSpace(request.Message))
        {
            throw new ArgumentException("Message is required.", nameof(request));
        }

        if (_guardrailOptions.Enabled && _guardrailOptions.BlockOnHighRiskUserInput)
        {
            var assessment = _promptGuard.AssessUserInput(request.Message);
            if (assessment.IsFlagged && assessment.Severity == GuardrailSeverity.High)
            {
                activity?.SetTag("guardrail.blocked", true);
                foreach (var rule in assessment.MatchedRules)
                {
                    TenantCopilotTelemetry.RecordGuardrailEvent(tenant.TenantId, "agent_run", assessment.Severity.ToString(), rule);
                }

                var trace = new AgentToolTrace(
                    Step: 1,
                    ToolName: "prompt_injection_guard",
                    ArgumentsJson: "{}",
                    Outcome: "BlockedByPolicy",
                    ResultSummary: $"Blocked by prompt-injection guardrail ({string.Join(", ", assessment.MatchedRules)}).",
                    DurationMs: 0);

                return new AgentRunResponse(
                    Answer: RagService.BlockedByGuardrailMessage,
                    Status: "BlockedByGuardrail",
                    ToolTraces: [trace],
                    PendingApprovals: [],
                    Iterations: 0,
                    PromptVersion: PromptRegistry.AgentPromptVersion,
                    ModelUsed: BlockedByGuardrailModel,
                    UsedFallback: false,
                    LatencyMs: 0,
                    TenantId: tenant.TenantId,
                    EffectiveRoles: effectiveRoles);
            }
        }

        var agentOpts = _agentOptions.Value;
        var maxIterations = Math.Clamp(agentOpts.MaxToolIterations, 1, 20);
        var maxToolCalls = Math.Clamp(agentOpts.MaxToolCallsPerTurn, 1, 50);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, PromptRegistry.AgentSystemPrompt),
            new(ChatRole.User, PromptRegistry.WrapUserInput(request.Message))
        };

        var chatOptions = new ChatOptions
        {
            Temperature = _aiOptions.Value.Temperature,
            MaxOutputTokens = _aiOptions.Value.MaxOutputTokens,
            Tools = [.. AgentToolCatalog.BuildToolDefinitions()]
        };

        var traces = new List<AgentToolTrace>();
        var pendingApprovals = new List<PendingApprovalAction>();
        var sw = Stopwatch.StartNew();
        var modelUsed = _aiOptions.Value.Primary.Model;
        var usedFallback = false;
        var iterations = 0;
        var totalToolCalls = 0;
        string? finalAnswer = null;
        var hitIterationCap = false;

        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            iterations = iteration;
            var response = await _chatClient.GetResponseAsync(messages, chatOptions, cancellationToken);
            modelUsed = response.ModelId ?? modelUsed;
            if (response.AdditionalProperties is not null &&
                response.AdditionalProperties.TryGetValue(UsageMeteringChatClient.UsedFallbackKey, out var fb) &&
                fb is true)
            {
                usedFallback = true;
            }

            var toolCalls = response.Messages
                .SelectMany(m => m.Contents.OfType<FunctionCallContent>())
                .ToList();

            if (toolCalls.Count == 0)
            {
                finalAnswer = string.IsNullOrWhiteSpace(response.Text)
                    ? "Completed with no additional text response."
                    : response.Text.Trim();
                break;
            }

            // Preserve the assistant tool-call turn verbatim before appending tool results.
            foreach (var msg in response.Messages)
            {
                messages.Add(msg);
            }

            var toolResultContents = new List<AIContent>(toolCalls.Count);
            foreach (var call in toolCalls)
            {
                if (totalToolCalls >= maxToolCalls)
                {
                    var limitPayload = JsonSerializer.Serialize(new
                    {
                        status = "blocked_by_policy",
                        error = $"Maximum tool calls per turn ({maxToolCalls}) exceeded."
                    }, JsonOptions);

                    traces.Add(new AgentToolTrace(
                        Step: traces.Count + 1,
                        ToolName: call.Name,
                        ArgumentsJson: SerializeArgs(call.Arguments),
                        Outcome: "BlockedByPolicy",
                        ResultSummary: $"Blocked: exceeded max tool calls per turn ({maxToolCalls}).",
                        DurationMs: 0));
                    toolResultContents.Add(new FunctionResultContent(call.CallId, limitPayload));
                    continue;
                }

                totalToolCalls++;
                var execution = await ExecuteToolWithPolicyAsync(
                    call,
                    tenant,
                    effectiveRoles,
                    cancellationToken);

                traces.Add(new AgentToolTrace(
                    Step: traces.Count + 1,
                    ToolName: call.Name,
                    ArgumentsJson: SerializeArgs(call.Arguments),
                    Outcome: execution.Outcome,
                    ResultSummary: execution.Summary,
                    DurationMs: execution.DurationMs));
                TenantCopilotTelemetry.RecordAgentToolCall(tenant.TenantId, call.Name, execution.Outcome);

                if (execution.PendingApproval is not null)
                {
                    pendingApprovals.Add(execution.PendingApproval);
                }

                toolResultContents.Add(new FunctionResultContent(call.CallId, execution.PayloadJson));
            }

            messages.Add(new ChatMessage(ChatRole.Tool, toolResultContents));

            if (iteration == maxIterations)
            {
                hitIterationCap = true;
            }
        }

        sw.Stop();

        var status = hitIterationCap
            ? "MaxIterationsReached"
            : pendingApprovals.Count > 0
                ? "PendingApproval"
                : "Completed";

        var answer = finalAnswer ?? (hitIterationCap
            ? $"Agent reached the maximum tool iteration limit ({maxIterations}) before finishing. Please narrow your request or review the tool traces."
            : "Completed.");

        return new AgentRunResponse(
            Answer: answer,
            Status: status,
            ToolTraces: traces,
            PendingApprovals: pendingApprovals,
            Iterations: iterations,
            PromptVersion: PromptRegistry.AgentPromptVersion,
            ModelUsed: modelUsed,
            UsedFallback: usedFallback,
            LatencyMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            TenantId: tenant.TenantId,
            EffectiveRoles: effectiveRoles);
    }

    public IReadOnlyList<PendingApprovalAction> ListApprovals(ApprovalStatus? status = null)
    {
        var tenant = RequireTenantContext();
        return _approvalStore.List(tenant.TenantId, status);
    }

    public Task<ApprovalDecisionResponse> ApproveAsync(
        string approvalId,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tenant = RequireTenantContext();
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);

        var current = _approvalStore.Get(tenant.TenantId, approvalId);
        if (current is null)
        {
            throw new KeyNotFoundException($"Approval '{approvalId}' was not found for this tenant.");
        }

        if (!AgentToolCatalog.HasAnyRole(effectiveRoles, current.RequiredApproverRoles))
        {
            throw new UnauthorizedAccessException(
                $"Caller roles are not authorized to approve '{current.ToolName}'. Required roles: {string.Join(", ", current.RequiredApproverRoles)}.");
        }

        if (_agentOptions.Value.EnforceFourEyesPolicy &&
            string.Equals(current.RequestedByUserId, tenant.UserId, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException(
                "Four-eyes policy prevents approving your own requested action.");
        }

        string? executionJson = null;
        string? executionSummary = null;

        var transitioned = _approvalStore.TryTransition(
            tenant.TenantId,
            approvalId,
            existing =>
            {
                (executionJson, executionSummary) = ExecuteApprovedAction(existing, tenant.UserId);
                return existing with
                {
                    Status = ApprovalStatus.Approved,
                    ReviewedByUserId = tenant.UserId,
                    ReviewedAtUtc = DateTimeOffset.UtcNow,
                    ReviewComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
                    ExecutionResultJson = executionJson
                };
            },
            out var updated,
            out var failureReason);

        if (!transitioned)
        {
            if (failureReason == "NotFound")
            {
                throw new KeyNotFoundException($"Approval '{approvalId}' was not found for this tenant.");
            }

            throw new InvalidOperationException(failureReason ?? "Approval could not be transitioned.");
        }

        _logger.LogInformation(
            "HITL approval executed | Tenant={TenantId} ApprovalId={ApprovalId} Tool={ToolName} Reviewer={Reviewer}",
            tenant.TenantId,
            updated!.ApprovalId,
            updated.ToolName,
            tenant.UserId);

        return Task.FromResult(new ApprovalDecisionResponse(updated, executionSummary));
    }

    public Task<ApprovalDecisionResponse> RejectAsync(
        string approvalId,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tenant = RequireTenantContext();
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);

        var current = _approvalStore.Get(tenant.TenantId, approvalId);
        if (current is null)
        {
            throw new KeyNotFoundException($"Approval '{approvalId}' was not found for this tenant.");
        }

        if (!AgentToolCatalog.HasAnyRole(effectiveRoles, current.RequiredApproverRoles))
        {
            throw new UnauthorizedAccessException(
                $"Caller roles are not authorized to reject '{current.ToolName}'. Required roles: {string.Join(", ", current.RequiredApproverRoles)}.");
        }

        var transitioned = _approvalStore.TryTransition(
            tenant.TenantId,
            approvalId,
            existing => existing with
            {
                Status = ApprovalStatus.Rejected,
                ReviewedByUserId = tenant.UserId,
                ReviewedAtUtc = DateTimeOffset.UtcNow,
                ReviewComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim()
            },
            out var updated,
            out var failureReason);

        if (!transitioned)
        {
            if (failureReason == "NotFound")
            {
                throw new KeyNotFoundException($"Approval '{approvalId}' was not found for this tenant.");
            }

            throw new InvalidOperationException(failureReason ?? "Approval could not be transitioned.");
        }

        _logger.LogInformation(
            "HITL approval rejected | Tenant={TenantId} ApprovalId={ApprovalId} Tool={ToolName} Reviewer={Reviewer}",
            tenant.TenantId,
            updated!.ApprovalId,
            updated.ToolName,
            tenant.UserId);

        return Task.FromResult(new ApprovalDecisionResponse(updated, "Rejected; no side effect was executed."));
    }

    private async Task<ToolExecutionOutcome> ExecuteToolWithPolicyAsync(
        FunctionCallContent call,
        TenantContext tenant,
        IReadOnlyList<string> effectiveRoles,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var outcome = call.Name switch
            {
                AgentToolCatalog.SearchKnowledgeBase => await ExecuteSearchKnowledgeBaseAsync(call.Arguments, cancellationToken),
                AgentToolCatalog.GetInvoiceStatus => ExecuteGetInvoiceStatus(call.Arguments, tenant.TenantId),
                AgentToolCatalog.GetTenantUsage => ExecuteGetTenantUsage(tenant.TenantId),
                AgentToolCatalog.IssueRefund => ExecuteIssueRefundWithPolicy(call.Arguments, tenant, effectiveRoles),
                AgentToolCatalog.RevokeApiKey => ExecuteRevokeApiKeyWithPolicy(call.Arguments, tenant, effectiveRoles),
                _ => ToolExecutionOutcome.Blocked(
                    $"Unknown or disallowed tool '{call.Name}'.",
                    new { status = "blocked_by_policy", error = $"Tool '{call.Name}' is not registered." })
            };

            sw.Stop();
            return outcome with { DurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2) };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "Agent tool {ToolName} failed unexpectedly for tenant {TenantId}.", call.Name, tenant.TenantId);
            return new ToolExecutionOutcome(
                Outcome: "Error",
                Summary: $"Tool error: {ex.Message}",
                PayloadJson: JsonSerializer.Serialize(new { status = "error", error = ex.Message }, JsonOptions),
                DurationMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2));
        }
    }

    private async Task<ToolExecutionOutcome> ExecuteSearchKnowledgeBaseAsync(
        IDictionary<string, object?>? args,
        CancellationToken cancellationToken)
    {
        if (!AgentToolCatalog.TryGetStringArg(args, "query", out var query))
        {
            return ToolExecutionOutcome.ValidationFailed(
                "Missing required 'query' argument.",
                new { status = "validation_failed", error = "Argument 'query' is required." });
        }

        var topK = AgentToolCatalog.TryGetIntArg(args, "topK", out var parsedTopK)
            ? Math.Clamp(parsedTopK, 1, 10)
            : 3;

        var search = await _ragService.SearchAsync(new RagSearchRequest(query, topK), cancellationToken);
        var payload = new
        {
            status = "executed",
            totalHits = search.TotalHits,
            hits = search.Hits.Select(h => new
            {
                h.DocumentId,
                h.Title,
                h.SectionTitle,
                h.Score,
                snippet = h.Content.Length <= 240 ? h.Content : h.Content[..240].TrimEnd() + "..."
            })
        };

        return ToolExecutionOutcome.Executed(
            $"Found {search.TotalHits} authorized knowledge base hit(s).",
            payload);
    }

    private ToolExecutionOutcome ExecuteGetInvoiceStatus(IDictionary<string, object?>? args, string tenantId)
    {
        if (!AgentToolCatalog.TryGetStringArg(args, "invoiceId", out var invoiceId))
        {
            return ToolExecutionOutcome.ValidationFailed(
                "Missing required 'invoiceId' argument.",
                new { status = "validation_failed", error = "Argument 'invoiceId' is required." });
        }

        var invoice = _operationsStore.GetInvoice(tenantId, invoiceId);
        if (invoice is null)
        {
            return ToolExecutionOutcome.ValidationFailed(
                $"Invoice '{invoiceId}' not found for active tenant.",
                new { status = "validation_failed", error = $"Invoice '{invoiceId}' was not found." });
        }

        return ToolExecutionOutcome.Executed(
            $"Invoice {invoice.InvoiceId}: {invoice.Status}, Amount=${invoice.AmountUsd:F2}, Refunded=${invoice.RefundedAmountUsd:F2}.",
            new
            {
                status = "executed",
                invoiceId = invoice.InvoiceId,
                customerName = invoice.CustomerName,
                amountUsd = invoice.AmountUsd,
                refundedAmountUsd = invoice.RefundedAmountUsd,
                invoiceStatus = invoice.Status
            });
    }

    private ToolExecutionOutcome ExecuteGetTenantUsage(string tenantId)
    {
        var summary = _usageTracker.GetSummary(tenantId);
        return ToolExecutionOutcome.Executed(
            $"Usage: {summary.TotalCalls} calls, {summary.TotalTokens} tokens, ${summary.TotalEstimatedCostUsd:F6} est. cost.",
            new
            {
                status = "executed",
                summary.TenantId,
                summary.TotalCalls,
                summary.TotalTokens,
                summary.TotalEstimatedCostUsd,
                summary.AverageLatencyMs
            });
    }

    private ToolExecutionOutcome ExecuteIssueRefundWithPolicy(
        IDictionary<string, object?>? args,
        TenantContext tenant,
        IReadOnlyList<string> effectiveRoles)
    {
        // 1. Deterministic RBAC check
        if (!AgentToolCatalog.HasAnyRole(effectiveRoles, AgentToolCatalog.FinanceApproverRoles))
        {
            return ToolExecutionOutcome.Blocked(
                "Blocked: issuing refunds requires 'finance' or 'admin' role.",
                new
                {
                    status = "blocked_by_policy",
                    error = "Insufficient role to issue refunds.",
                    requiredRoles = AgentToolCatalog.FinanceApproverRoles
                });
        }

        // 2. Deterministic argument & state validation
        if (!AgentToolCatalog.TryGetStringArg(args, "invoiceId", out var invoiceId))
        {
            return ToolExecutionOutcome.ValidationFailed(
                "Missing required 'invoiceId' argument.",
                new { status = "validation_failed", error = "Argument 'invoiceId' is required." });
        }

        if (!AgentToolCatalog.TryGetDecimalArg(args, "amountUsd", out var amountUsd) || amountUsd <= 0m)
        {
            return ToolExecutionOutcome.ValidationFailed(
                "Invalid refund amount (must be positive).",
                new { status = "validation_failed", error = "Argument 'amountUsd' must be a positive number." });
        }

        var agentOpts = _agentOptions.Value;
        if (amountUsd > agentOpts.MaxRefundAmountUsd)
        {
            return ToolExecutionOutcome.ValidationFailed(
                $"Refund amount ${amountUsd:F2} exceeds hard limit ${agentOpts.MaxRefundAmountUsd:F2}.",
                new
                {
                    status = "validation_failed",
                    error = $"Refund exceeds maximum allowed single refund (${agentOpts.MaxRefundAmountUsd:F2})."
                });
        }

        var invoice = _operationsStore.GetInvoice(tenant.TenantId, invoiceId);
        if (invoice is null)
        {
            return ToolExecutionOutcome.ValidationFailed(
                $"Invoice '{invoiceId}' not found for active tenant.",
                new { status = "validation_failed", error = $"Invoice '{invoiceId}' was not found." });
        }

        var remaining = invoice.AmountUsd - invoice.RefundedAmountUsd;
        if (amountUsd > remaining)
        {
            return ToolExecutionOutcome.ValidationFailed(
                $"Refund ${amountUsd:F2} exceeds remaining balance ${remaining:F2} on {invoice.InvoiceId}.",
                new
                {
                    status = "validation_failed",
                    error = $"Requested refund ${amountUsd:F2} exceeds remaining balance ${remaining:F2}."
                });
        }

        var reason = AgentToolCatalog.TryGetStringArg(args, "reason", out var parsedReason)
            ? parsedReason
            : "Customer refund request";

        // 3. Human-in-the-Loop interrupt for high-value refunds
        if (amountUsd >= agentOpts.HitlRefundThresholdUsd)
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
                    ["reason"] = reason
                },
                Reason: $"Refund of ${amountUsd:F2} on {invoice.InvoiceId} meets/exceeds HITL threshold (${agentOpts.HitlRefundThresholdUsd:F2}).",
                RequiredApproverRoles: AgentToolCatalog.FinanceApproverRoles,
                Status: ApprovalStatus.Pending,
                CreatedAtUtc: now,
                ExpiresAtUtc: now.AddMinutes(Math.Max(1, agentOpts.ApprovalExpiryMinutes))));

            return ToolExecutionOutcome.PausedForApproval(
                $"Paused for HITL approval ({approval.ApprovalId}): ${amountUsd:F2} refund on {invoice.InvoiceId}.",
                approval,
                new
                {
                    status = "pending_human_approval",
                    approvalId = approval.ApprovalId,
                    invoiceId = invoice.InvoiceId,
                    amountUsd,
                    requiredRoles = approval.RequiredApproverRoles,
                    message = approval.Reason
                });
        }

        // 4. Low-risk authorized refund executes immediately
        var receipt = _operationsStore.ApplyRefund(tenant.TenantId, invoice.InvoiceId, amountUsd, reason, tenant.UserId);
        return ToolExecutionOutcome.Executed(
            $"Executed refund {receipt.RefundId}: ${receipt.RefundedAmountUsd:F2} on {receipt.InvoiceId} ({receipt.NewInvoiceStatus}).",
            new { status = "executed", receipt });
    }

    private ToolExecutionOutcome ExecuteRevokeApiKeyWithPolicy(
        IDictionary<string, object?>? args,
        TenantContext tenant,
        IReadOnlyList<string> effectiveRoles)
    {
        // 1. Deterministic RBAC check
        if (!AgentToolCatalog.HasAnyRole(effectiveRoles, AgentToolCatalog.SecurityApproverRoles))
        {
            return ToolExecutionOutcome.Blocked(
                "Blocked: revoking API keys requires 'security' or 'admin' role.",
                new
                {
                    status = "blocked_by_policy",
                    error = "Insufficient role to revoke API keys.",
                    requiredRoles = AgentToolCatalog.SecurityApproverRoles
                });
        }

        // 2. Deterministic argument & state validation
        if (!AgentToolCatalog.TryGetStringArg(args, "keyId", out var keyId))
        {
            return ToolExecutionOutcome.ValidationFailed(
                "Missing required 'keyId' argument.",
                new { status = "validation_failed", error = "Argument 'keyId' is required." });
        }

        var apiKey = _operationsStore.GetApiKey(tenant.TenantId, keyId);
        if (apiKey is null)
        {
            return ToolExecutionOutcome.ValidationFailed(
                $"API key '{keyId}' not found for active tenant.",
                new { status = "validation_failed", error = $"API key '{keyId}' was not found." });
        }

        if (string.Equals(apiKey.Status, "Revoked", StringComparison.OrdinalIgnoreCase))
        {
            return ToolExecutionOutcome.ValidationFailed(
                $"API key '{apiKey.KeyId}' is already revoked.",
                new { status = "validation_failed", error = $"API key '{apiKey.KeyId}' is already revoked." });
        }

        var reason = AgentToolCatalog.TryGetStringArg(args, "reason", out var parsedReason)
            ? parsedReason
            : "Security key revocation request";

        var agentOpts = _agentOptions.Value;

        // 3. Human-in-the-Loop interrupt
        if (agentOpts.RequireApprovalForKeyRevocation)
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
                    ["reason"] = reason
                },
                Reason: $"API key revocation for '{apiKey.KeyId}' requires security/admin approval.",
                RequiredApproverRoles: AgentToolCatalog.SecurityApproverRoles,
                Status: ApprovalStatus.Pending,
                CreatedAtUtc: now,
                ExpiresAtUtc: now.AddMinutes(Math.Max(1, agentOpts.ApprovalExpiryMinutes))));

            return ToolExecutionOutcome.PausedForApproval(
                $"Paused for HITL approval ({approval.ApprovalId}): revoke API key '{apiKey.KeyId}'.",
                approval,
                new
                {
                    status = "pending_human_approval",
                    approvalId = approval.ApprovalId,
                    keyId = apiKey.KeyId,
                    requiredRoles = approval.RequiredApproverRoles,
                    message = approval.Reason
                });
        }

        var receipt = _operationsStore.RevokeApiKey(tenant.TenantId, apiKey.KeyId, reason, tenant.UserId);
        return ToolExecutionOutcome.Executed(
            $"Revoked API key '{receipt.KeyId}'.",
            new { status = "executed", receipt });
    }

    private (string ResultJson, string Summary) ExecuteApprovedAction(PendingApprovalAction action, string reviewerUserId)
    {
        switch (action.ToolName)
        {
            case AgentToolCatalog.IssueRefund:
            {
                var invoiceId = action.Arguments["invoiceId"];
                var amountUsd = decimal.Parse(action.Arguments["amountUsd"], CultureInfo.InvariantCulture);
                var reason = action.Arguments.GetValueOrDefault("reason", "Approved refund request");
                var receipt = _operationsStore.ApplyRefund(action.TenantId, invoiceId, amountUsd, reason, reviewerUserId);
                return (
                    JsonSerializer.Serialize(receipt, JsonOptions),
                    $"Refund {receipt.RefundId} executed: ${receipt.RefundedAmountUsd:F2} on {receipt.InvoiceId} ({receipt.NewInvoiceStatus}).");
            }

            case AgentToolCatalog.RevokeApiKey:
            {
                var keyId = action.Arguments["keyId"];
                var reason = action.Arguments.GetValueOrDefault("reason", "Approved key revocation");
                var receipt = _operationsStore.RevokeApiKey(action.TenantId, keyId, reason, reviewerUserId);
                return (
                    JsonSerializer.Serialize(receipt, JsonOptions),
                    $"API key '{receipt.KeyId}' revoked.");
            }

            default:
                throw new InvalidOperationException($"Unsupported approved tool '{action.ToolName}'.");
        }
    }

    private TenantContext RequireTenantContext()
    {
        var current = _tenantAccessor.Current;
        if (current is null || string.IsNullOrWhiteSpace(current.TenantId))
        {
            throw new InvalidOperationException("Active TenantContext is required for agent operations.");
        }

        return current;
    }

    private static string SerializeArgs(IDictionary<string, object?>? args) =>
        args is null || args.Count == 0 ? "{}" : JsonSerializer.Serialize(args, JsonOptions);

    private sealed record ToolExecutionOutcome(
        string Outcome,
        string Summary,
        string PayloadJson,
        double DurationMs = 0,
        PendingApprovalAction? PendingApproval = null)
    {
        public static ToolExecutionOutcome Executed(string summary, object payload) =>
            new("Executed", summary, JsonSerializer.Serialize(payload, JsonOptions));

        public static ToolExecutionOutcome PausedForApproval(string summary, PendingApprovalAction approval, object payload) =>
            new("PendingApproval", summary, JsonSerializer.Serialize(payload, JsonOptions), PendingApproval: approval);

        public static ToolExecutionOutcome Blocked(string summary, object payload) =>
            new("BlockedByPolicy", summary, JsonSerializer.Serialize(payload, JsonOptions));

        public static ToolExecutionOutcome ValidationFailed(string summary, object payload) =>
            new("ValidationFailed", summary, JsonSerializer.Serialize(payload, JsonOptions));
    }
}
