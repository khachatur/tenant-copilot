using System.Text.Json.Serialization;

namespace TenantCopilot.Core.Models;

public sealed record TenantInvoice(
    string InvoiceId,
    string TenantId,
    string CustomerName,
    decimal AmountUsd,
    string Status,
    decimal RefundedAmountUsd,
    DateTimeOffset IssuedAtUtc);

public sealed record TenantApiKey(
    string KeyId,
    string TenantId,
    string Label,
    string Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? RevokedAtUtc = null);

public sealed record RefundExecutionReceipt(
    string RefundId,
    string TenantId,
    string InvoiceId,
    decimal RefundedAmountUsd,
    string NewInvoiceStatus,
    string Reason,
    string ExecutedByUserId,
    DateTimeOffset ExecutedAtUtc);

public sealed record KeyRevocationReceipt(
    string TenantId,
    string KeyId,
    string NewStatus,
    string Reason,
    string ExecutedByUserId,
    DateTimeOffset ExecutedAtUtc);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ApprovalStatus
{
    Pending,
    Approved,
    Rejected,
    Expired
}

public sealed record PendingApprovalAction(
    string ApprovalId,
    string TenantId,
    string RequestedByUserId,
    string ToolName,
    IReadOnlyDictionary<string, string> Arguments,
    string Reason,
    IReadOnlyList<string> RequiredApproverRoles,
    ApprovalStatus Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string? ReviewedByUserId = null,
    DateTimeOffset? ReviewedAtUtc = null,
    string? ReviewComment = null,
    string? ExecutionResultJson = null);

public sealed record AgentRunRequest(string Message);

public sealed record AgentToolTrace(
    int Step,
    string ToolName,
    string ArgumentsJson,
    string Outcome,
    string ResultSummary,
    double DurationMs);

public sealed record AgentRunResponse(
    string Answer,
    string Status,
    IReadOnlyList<AgentToolTrace> ToolTraces,
    IReadOnlyList<PendingApprovalAction> PendingApprovals,
    int Iterations,
    string PromptVersion,
    string ModelUsed,
    bool UsedFallback,
    double LatencyMs,
    string TenantId,
    IReadOnlyList<string> EffectiveRoles);

public sealed record ApprovalDecisionRequest(string? Comment = null);

public sealed record ApprovalDecisionResponse(
    PendingApprovalAction Approval,
    string? ExecutionSummary);
