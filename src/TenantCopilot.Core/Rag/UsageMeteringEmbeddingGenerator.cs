using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Observability;
using TenantCopilot.Core.Options;

namespace TenantCopilot.Core.Rag;

/// <summary>
/// Custom <see cref="DelegatingEmbeddingGenerator{TInput,TEmbedding}"/> middleware that meters
/// embedding latency, tokens, and estimated USD cost per tenant.
/// </summary>
public sealed class UsageMeteringEmbeddingGenerator
    : DelegatingEmbeddingGenerator<string, Embedding<float>>
{
    private readonly ITenantContextAccessor _tenantAccessor;
    private readonly IUsageTracker _usageTracker;
    private readonly IOptions<RagOptions> _options;
    private readonly ILogger<UsageMeteringEmbeddingGenerator> _logger;

    public UsageMeteringEmbeddingGenerator(
        IEmbeddingGenerator<string, Embedding<float>> innerGenerator,
        ITenantContextAccessor tenantAccessor,
        IUsageTracker usageTracker,
        IOptions<RagOptions> options,
        ILogger<UsageMeteringEmbeddingGenerator> logger)
        : base(innerGenerator)
    {
        _tenantAccessor = tenantAccessor;
        _usageTracker = usageTracker;
        _options = options;
        _logger = logger;
    }

    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputList = values as IList<string> ?? values.ToList();
        var sw = Stopwatch.StartNew();
        var result = await base.GenerateAsync(inputList, options, cancellationToken);
        sw.Stop();

        var config = _options.Value.Embeddings;
        var provider = string.IsNullOrWhiteSpace(config.Provider) ? "Mock" : config.Provider;
        var modelId = result.FirstOrDefault()?.ModelId ?? config.Model;

        var estimatedTokens = inputList.Sum(v => string.IsNullOrEmpty(v) ? 0L : Math.Max(1L, (long)Math.Ceiling(v.Length / 4.0)));
        var inputTokens = result.Usage?.InputTokenCount ?? estimatedTokens;
        var totalTokens = result.Usage?.TotalTokenCount ?? inputTokens;
        var costUsd = (inputTokens / 1_000_000m) * config.CostPer1MTokens;

        var tenantId = _tenantAccessor.Current?.TenantId ?? "anonymous";
        var record = new AiUsageRecord(
            TimestampUtc: DateTimeOffset.UtcNow,
            TenantId: tenantId,
            Provider: $"Embedding:{provider}",
            ModelId: modelId,
            InputTokens: inputTokens,
            OutputTokens: 0,
            TotalTokens: totalTokens,
            LatencyMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            EstimatedCostUsd: Math.Round(costUsd, 8),
            UsedFallback: false);

        _usageTracker.Record(record);
        TenantCopilotTelemetry.RecordAiCall(
            record.TenantId,
            record.Provider,
            record.ModelId,
            record.InputTokens,
            record.OutputTokens,
            record.LatencyMs,
            record.EstimatedCostUsd,
            record.UsedFallback);

        _logger.LogInformation(
            "Embedding call metered | Tenant={TenantId} Provider={Provider} Model={ModelId} Inputs={InputCount} Tokens={TotalTokens} LatencyMs={LatencyMs} CostUsd={CostUsd}",
            record.TenantId,
            record.Provider,
            record.ModelId,
            inputList.Count,
            record.TotalTokens,
            record.LatencyMs,
            record.EstimatedCostUsd);

        return result;
    }
}
