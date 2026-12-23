using System.Collections.Concurrent;
using TenantCopilot.Core.Models;

namespace TenantCopilot.Core.Middleware;

public interface IUsageTracker
{
    void Record(AiUsageRecord record);
    TenantUsageSummary GetSummary(string tenantId);
}

/// <summary>
/// Thread-safe in-memory per-tenant usage store for Day 1 MVP.
/// Can be swapped for SQL Server / PostgreSQL / Redis without changing any middleware.
/// </summary>
public sealed class InMemoryUsageTracker : IUsageTracker
{
    private const int MaxRecentPerTenant = 100;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<AiUsageRecord>> _recordsByTenant =
        new(StringComparer.OrdinalIgnoreCase);

    public void Record(AiUsageRecord record)
    {
        var queue = _recordsByTenant.GetOrAdd(record.TenantId, _ => new ConcurrentQueue<AiUsageRecord>());
        queue.Enqueue(record);

        while (queue.Count > MaxRecentPerTenant && queue.TryDequeue(out _))
        {
            // Keep bounded memory footprint in demo/MVP mode.
        }
    }

    public TenantUsageSummary GetSummary(string tenantId)
    {
        if (!_recordsByTenant.TryGetValue(tenantId, out var queue))
        {
            return new TenantUsageSummary(tenantId, 0, 0, 0, 0, 0m, 0d, 0, []);
        }

        var snapshot = queue.ToArray();
        if (snapshot.Length == 0)
        {
            return new TenantUsageSummary(tenantId, 0, 0, 0, 0, 0m, 0d, 0, []);
        }

        var totalInput = snapshot.Sum(r => r.InputTokens);
        var totalOutput = snapshot.Sum(r => r.OutputTokens);
        var totalTokens = snapshot.Sum(r => r.TotalTokens);
        var totalCost = snapshot.Sum(r => r.EstimatedCostUsd);
        var avgLatency = snapshot.Average(r => r.LatencyMs);
        var fallbackCount = snapshot.Count(r => r.UsedFallback);

        return new TenantUsageSummary(
            TenantId: tenantId,
            TotalCalls: snapshot.Length,
            TotalInputTokens: totalInput,
            TotalOutputTokens: totalOutput,
            TotalTokens: totalTokens,
            TotalEstimatedCostUsd: Math.Round(totalCost, 8),
            AverageLatencyMs: Math.Round(avgLatency, 2),
            FallbackCount: fallbackCount,
            RecentRecords: snapshot.Reverse().Take(25).ToList());
    }
}
