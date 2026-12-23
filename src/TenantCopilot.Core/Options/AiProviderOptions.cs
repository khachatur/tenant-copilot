namespace TenantCopilot.Core.Options;

public sealed class AiProviderOptions
{
    public const string SectionName = "Ai";

    public ProviderConfig Primary { get; set; } = new();

    public ProviderConfig? Fallback { get; set; }

    public int TimeoutSeconds { get; set; } = 30;

    public int MaxOutputTokens { get; set; } = 1024;

    public float Temperature { get; set; } = 0.2f;

    /// <summary>
    /// Deterministic escalation threshold: any LLM triage result below this confidence
    /// is unconditionally routed to human review.
    /// </summary>
    public double LowConfidenceThreshold { get; set; } = 0.70;
}

public sealed class ProviderConfig
{
    /// <summary>
    /// Supported values: "Mock", "Gemini", "OpenAI", "Ollama".
    /// </summary>
    public string Provider { get; set; } = "Mock";

    public string Model { get; set; } = "demo-local-v1";

    public string? ApiKey { get; set; }

    public string? Endpoint { get; set; }

    /// <summary>
    /// Pricing metadata used by UsageMeteringChatClient to estimate per-tenant USD cost.
    /// </summary>
    public decimal InputCostPer1MTokens { get; set; } = 0m;

    public decimal OutputCostPer1MTokens { get; set; } = 0m;
}
