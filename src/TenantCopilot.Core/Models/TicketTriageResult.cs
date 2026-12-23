using System.Text.Json.Serialization;

namespace TenantCopilot.Core.Models;

/// <summary>
/// Strongly-typed structured output returned by the LLM during ticket triage.
/// </summary>
public sealed record TicketTriageResult
{
    [JsonPropertyName("category")]
    public string Category { get; init; } = "General";

    [JsonPropertyName("priority")]
    public string Priority { get; init; } = "Medium";

    [JsonPropertyName("summary")]
    public string Summary { get; init; } = string.Empty;

    [JsonPropertyName("suggestedActions")]
    public IReadOnlyList<string> SuggestedActions { get; init; } = [];

    [JsonPropertyName("confidence")]
    public double Confidence { get; init; }

    [JsonPropertyName("needsHumanReview")]
    public bool NeedsHumanReview { get; init; }

    [JsonPropertyName("escalationReason")]
    public string? EscalationReason { get; init; }
}

public sealed record TriageRequest(string Message);

public sealed record TriageResponse(
    TicketTriageResult Result,
    string PromptVersion,
    string ModelUsed,
    bool UsedFallback,
    double LatencyMs);

public sealed record ChatRequest(string Message);
