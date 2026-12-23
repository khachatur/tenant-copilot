namespace TenantCopilot.Core.Options;

public sealed class GuardrailOptions
{
    public const string SectionName = "Guardrails";

    public bool Enabled { get; set; } = true;

    public bool BlockOnHighRiskUserInput { get; set; } = true;

    public bool SanitizeRetrievedChunks { get; set; } = true;

    public bool RedactSensitiveOutput { get; set; } = true;
}

public sealed class ObservabilityOptions
{
    public const string SectionName = "Observability";

    public bool Enabled { get; set; } = true;

    public string ServiceName { get; set; } = "TenantCopilot.Api";

    public string? OtlpEndpoint { get; set; } = "http://localhost:4317";
}
