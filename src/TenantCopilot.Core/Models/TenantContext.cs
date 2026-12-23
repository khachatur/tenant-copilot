namespace TenantCopilot.Core.Models;

/// <summary>
/// Per-request multi-tenant identity flowing through the AI pipeline.
/// Stored in <see cref="ITenantContextAccessor"/> so delegating middleware can tag
/// every LLM invocation with the active tenant without polluting business signatures.
/// </summary>
public sealed record TenantContext(
    string TenantId,
    string UserId,
    IReadOnlyList<string> Roles);

public interface ITenantContextAccessor
{
    TenantContext? Current { get; set; }
}

public sealed class TenantContextAccessor : ITenantContextAccessor
{
    private static readonly AsyncLocal<TenantContext?> CurrentContext = new();

    public TenantContext? Current
    {
        get => CurrentContext.Value;
        set => CurrentContext.Value = value;
    }
}
