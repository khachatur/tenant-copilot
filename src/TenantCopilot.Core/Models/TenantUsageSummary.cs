namespace TenantCopilot.Core.Models;

public sealed record TenantUsageSummary(
    string TenantId,
    int TotalCalls,
    long TotalInputTokens,
    long TotalOutputTokens,
    long TotalTokens,
    decimal TotalEstimatedCostUsd,
    double AverageLatencyMs,
    int FallbackCount,
    IReadOnlyList<AiUsageRecord> RecentRecords);
