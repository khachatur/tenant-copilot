using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Observability;
using TenantCopilot.Core.Options;

namespace TenantCopilot.Core.Middleware;

/// <summary>
/// Custom <see cref="DelegatingChatClient"/> middleware capturing latency, token counts,
/// fallback indicator, and estimated USD cost per tenant on both standard and streaming calls.
/// </summary>
public sealed class UsageMeteringChatClient : DelegatingChatClient
{
    public const string UsedFallbackKey = "UsedFallback";
    public const string ProviderKey = "ProviderUsed";
    public const string LatencyMsKey = "LatencyMs";

    private readonly ITenantContextAccessor _tenantAccessor;
    private readonly IUsageTracker _usageTracker;
    private readonly IOptions<AiProviderOptions> _options;
    private readonly ILogger<UsageMeteringChatClient> _logger;

    public UsageMeteringChatClient(
        IChatClient innerClient,
        ITenantContextAccessor tenantAccessor,
        IUsageTracker usageTracker,
        IOptions<AiProviderOptions> options,
        ILogger<UsageMeteringChatClient> logger)
        : base(innerClient)
    {
        _tenantAccessor = tenantAccessor;
        _usageTracker = usageTracker;
        _options = options;
        _logger = logger;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        sw.Stop();

        var usedFallback = GetBoolProperty(response.AdditionalProperties, UsedFallbackKey);
        var providerConfig = usedFallback && _options.Value.Fallback is not null
            ? _options.Value.Fallback
            : _options.Value.Primary;

        var providerName = GetStringProperty(response.AdditionalProperties, ProviderKey) ?? providerConfig.Provider;
        var modelId = response.ModelId ?? providerConfig.Model;
        var inputTokens = response.Usage?.InputTokenCount ?? 0;
        var outputTokens = response.Usage?.OutputTokenCount ?? 0;
        var totalTokens = response.Usage?.TotalTokenCount ?? (inputTokens + outputTokens);

        response.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        response.AdditionalProperties[LatencyMsKey] = Math.Round(sw.Elapsed.TotalMilliseconds, 2);

        RecordUsage(providerName, modelId, inputTokens, outputTokens, totalTokens, sw.Elapsed.TotalMilliseconds, usedFallback, providerConfig);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        long inputTokens = 0;
        long outputTokens = 0;
        long totalTokens = 0;
        string? modelId = null;
        string? providerName = null;
        bool usedFallback = false;

        try
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                modelId ??= update.ModelId;
                if (GetBoolProperty(update.AdditionalProperties, UsedFallbackKey))
                {
                    usedFallback = true;
                }

                providerName ??= GetStringProperty(update.AdditionalProperties, ProviderKey);

                foreach (var content in update.Contents)
                {
                    if (content is UsageContent usageContent)
                    {
                        inputTokens += usageContent.Details.InputTokenCount ?? 0;
                        outputTokens += usageContent.Details.OutputTokenCount ?? 0;
                        totalTokens += usageContent.Details.TotalTokenCount ?? 0;
                    }
                }

                yield return update;
            }
        }
        finally
        {
            sw.Stop();
            var providerConfig = usedFallback && _options.Value.Fallback is not null
                ? _options.Value.Fallback
                : _options.Value.Primary;

            var effectiveTotal = totalTokens > 0 ? totalTokens : inputTokens + outputTokens;
            RecordUsage(
                providerName ?? providerConfig.Provider,
                modelId ?? providerConfig.Model,
                inputTokens,
                outputTokens,
                effectiveTotal,
                sw.Elapsed.TotalMilliseconds,
                usedFallback,
                providerConfig);
        }
    }

    private void RecordUsage(
        string provider,
        string modelId,
        long inputTokens,
        long outputTokens,
        long totalTokens,
        double latencyMs,
        bool usedFallback,
        ProviderConfig pricingConfig)
    {
        var tenantId = _tenantAccessor.Current?.TenantId ?? "anonymous";
        var estimatedCost =
            (inputTokens / 1_000_000m) * pricingConfig.InputCostPer1MTokens +
            (outputTokens / 1_000_000m) * pricingConfig.OutputCostPer1MTokens;

        var record = new AiUsageRecord(
            TimestampUtc: DateTimeOffset.UtcNow,
            TenantId: tenantId,
            Provider: provider,
            ModelId: modelId,
            InputTokens: inputTokens,
            OutputTokens: outputTokens,
            TotalTokens: totalTokens,
            LatencyMs: Math.Round(latencyMs, 2),
            EstimatedCostUsd: Math.Round(estimatedCost, 8),
            UsedFallback: usedFallback);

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

        var activity = Activity.Current;
        if (activity is not null)
        {
            activity.SetTag("tenant.id", record.TenantId);
            activity.SetTag("gen_ai.system", record.Provider);
            activity.SetTag("gen_ai.request.model", record.ModelId);
            activity.SetTag("gen_ai.usage.input_tokens", record.InputTokens);
            activity.SetTag("gen_ai.usage.output_tokens", record.OutputTokens);
        }

        _logger.LogInformation(
            "AI call metered | Tenant={TenantId} Provider={Provider} Model={ModelId} Tokens={TotalTokens} (in={InputTokens}, out={OutputTokens}) LatencyMs={LatencyMs} CostUsd={CostUsd} Fallback={UsedFallback}",
            record.TenantId,
            record.Provider,
            record.ModelId,
            record.TotalTokens,
            record.InputTokens,
            record.OutputTokens,
            record.LatencyMs,
            record.EstimatedCostUsd,
            record.UsedFallback);
    }

    private static bool GetBoolProperty(AdditionalPropertiesDictionary? props, string key) =>
        props is not null && props.TryGetValue(key, out var val) && val is true;

    private static string? GetStringProperty(AdditionalPropertiesDictionary? props, string key) =>
        props is not null && props.TryGetValue(key, out var val) ? val as string : null;
}
