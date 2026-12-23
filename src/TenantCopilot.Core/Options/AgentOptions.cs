namespace TenantCopilot.Core.Options;

public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    public int MaxToolIterations { get; set; } = 5;

    public int MaxToolCallsPerTurn { get; set; } = 8;

    /// <summary>
    /// Refunds at or above this USD amount deterministically pause for Human-in-the-Loop approval.
    /// </summary>
    public decimal HitlRefundThresholdUsd { get; set; } = 500m;

    /// <summary>
    /// Hard upper bound for a single refund request enforced before execution or approval creation.
    /// </summary>
    public decimal MaxRefundAmountUsd { get; set; } = 25_000m;

    public bool RequireApprovalForKeyRevocation { get; set; } = true;

    public int ApprovalExpiryMinutes { get; set; } = 60;

    /// <summary>
    /// When enabled, the user who initiated a sensitive tool call cannot approve their own request.
    /// </summary>
    public bool EnforceFourEyesPolicy { get; set; } = false;
}
