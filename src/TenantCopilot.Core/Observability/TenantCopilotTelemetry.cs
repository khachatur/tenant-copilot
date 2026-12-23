using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace TenantCopilot.Core.Observability;

/// <summary>
/// Centralized OpenTelemetry ActivitySource and Meter for TenantCopilot AI operations.
/// Zero-overhead when no listener/exporter is attached; seamlessly streams to Aspire Dashboard
/// or any OTLP backend when configured.
/// </summary>
public static class TenantCopilotTelemetry
{
    public const string ActivitySourceName = "TenantCopilot.AI";
    public const string MeterName = "TenantCopilot.AI";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, "1.0.0");
    public static readonly Meter Meter = new(MeterName, "1.0.0");

    public static readonly Counter<long> AiCallsCounter =
        Meter.CreateCounter<long>("tenantcopilot.ai.calls", description: "Total LLM and embedding calls");

    public static readonly Counter<long> AiTokensCounter =
        Meter.CreateCounter<long>("tenantcopilot.ai.tokens", unit: "tokens", description: "Total tokens processed");

    public static readonly Counter<double> AiCostCounter =
        Meter.CreateCounter<double>("tenantcopilot.ai.cost_usd", unit: "USD", description: "Estimated AI spend in USD");

    public static readonly Histogram<double> AiLatencyHistogram =
        Meter.CreateHistogram<double>("tenantcopilot.ai.latency_ms", unit: "ms", description: "AI call latency in milliseconds");

    public static readonly Counter<long> RagQueriesCounter =
        Meter.CreateCounter<long>("tenantcopilot.rag.queries", description: "Total RAG queries by grounded status");

    public static readonly Counter<long> AgentToolCallsCounter =
        Meter.CreateCounter<long>("tenantcopilot.agent.tool_calls", description: "Total agent tool executions by outcome");

    public static readonly Counter<long> GuardrailBlocksCounter =
        Meter.CreateCounter<long>("tenantcopilot.guardrail.blocks", description: "Total guardrail interventions");

    public static void RecordAiCall(
        string tenantId,
        string provider,
        string modelId,
        long inputTokens,
        long outputTokens,
        double latencyMs,
        decimal estimatedCostUsd,
        bool usedFallback)
    {
        var tags = new TagList
        {
            { "tenant.id", tenantId },
            { "gen_ai.system", provider },
            { "gen_ai.request.model", modelId },
            { "tenantcopilot.fallback", usedFallback }
        };

        AiCallsCounter.Add(1, tags);
        AiTokensCounter.Add(inputTokens, new TagList { { "tenant.id", tenantId }, { "token.type", "input" } });
        if (outputTokens > 0)
        {
            AiTokensCounter.Add(outputTokens, new TagList { { "tenant.id", tenantId }, { "token.type", "output" } });
        }

        if (estimatedCostUsd > 0m)
        {
            AiCostCounter.Add((double)estimatedCostUsd, tags);
        }

        AiLatencyHistogram.Record(latencyMs, tags);
    }

    public static void RecordRagQuery(string tenantId, bool grounded) =>
        RagQueriesCounter.Add(1, new TagList
        {
            { "tenant.id", tenantId },
            { "rag.grounded", grounded }
        });

    public static void RecordAgentToolCall(string tenantId, string toolName, string outcome) =>
        AgentToolCallsCounter.Add(1, new TagList
        {
            { "tenant.id", tenantId },
            { "agent.tool", toolName },
            { "agent.outcome", outcome }
        });

    public static void RecordGuardrailEvent(string tenantId, string surface, string severity, string rule) =>
        GuardrailBlocksCounter.Add(1, new TagList
        {
            { "tenant.id", tenantId },
            { "guardrail.surface", surface },
            { "guardrail.severity", severity },
            { "guardrail.rule", rule }
        });
}
