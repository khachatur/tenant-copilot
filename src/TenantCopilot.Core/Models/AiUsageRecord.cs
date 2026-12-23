namespace TenantCopilot.Core.Models;

/// <summary>
/// Telemetry record captured for every LLM call across any provider.
/// Forms the billing, FinOps, and observability backbone of a multi-tenant AI SaaS.
/// </summary>
public sealed record AiUsageRecord(
    DateTimeOffset TimestampUtc,
    string TenantId,
    string Provider,
    string ModelId,
    long InputTokens,
    long OutputTokens,
    long TotalTokens,
    double LatencyMs,
    decimal EstimatedCostUsd,
    bool UsedFallback);
