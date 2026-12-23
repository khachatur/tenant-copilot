using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Guardrails;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Observability;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Prompts;

namespace TenantCopilot.Core.Services;

/// <summary>
/// Demonstrates the Deterministic vs. Probabilistic Seam:
/// 1) The LLM performs probabilistic classification into a strongly-typed JSON schema.
/// 2) Deterministic C# guardrails validate, clamp, and enforce escalation rules AFTER generation.
/// </summary>
public sealed partial class TriageService
{
    private const decimal HighValueRefundThreshold = 500m;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> AllowedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Billing", "Technical", "Security", "Account", "General"
    };

    private static readonly HashSet<string> AllowedPriorities = new(StringComparer.OrdinalIgnoreCase)
    {
        "Low", "Medium", "High", "Critical"
    };

    private readonly IChatClient _chatClient;
    private readonly IOptions<AiProviderOptions> _options;
    private readonly ILogger<TriageService> _logger;
    private readonly IPromptInjectionGuard _promptGuard;

    public TriageService(
        IChatClient chatClient,
        IOptions<AiProviderOptions> options,
        ILogger<TriageService> logger,
        IPromptInjectionGuard? promptGuard = null)
    {
        _chatClient = chatClient;
        _options = options;
        _logger = logger;
        _promptGuard = promptGuard ?? new PromptInjectionGuard();
    }

    public async Task<TriageResponse> TriageAsync(string message, CancellationToken cancellationToken = default)
    {
        using var activity = TenantCopilotTelemetry.ActivitySource.StartActivity("triage.classify");
        var injectionAssessment = _promptGuard.AssessUserInput(message);
        if (injectionAssessment.IsFlagged)
        {
            activity?.SetTag("guardrail.flagged", true);
            foreach (var rule in injectionAssessment.MatchedRules)
            {
                TenantCopilotTelemetry.RecordGuardrailEvent("triage", "triage", injectionAssessment.Severity.ToString(), rule);
            }
        }
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, PromptRegistry.TriageSystemPrompt),
            new(ChatRole.User, PromptRegistry.WrapUserInput(message))
        };

        var chatOptions = new ChatOptions
        {
            Temperature = _options.Value.Temperature,
            MaxOutputTokens = _options.Value.MaxOutputTokens
        };

        var sw = Stopwatch.StartNew();
        ChatResponse<TicketTriageResult>? typedResponse = null;
        TicketTriageResult parsed;
        string modelUsed;
        bool usedFallback = false;

        try
        {
            typedResponse = await _chatClient.GetResponseAsync<TicketTriageResult>(
                messages,
                chatOptions,
                useJsonSchemaResponseFormat: true,
                cancellationToken: cancellationToken);

            modelUsed = typedResponse.ModelId ?? _options.Value.Primary.Model;
            usedFallback = IsFallback(typedResponse.AdditionalProperties);

            if (typedResponse.TryGetResult(out var structured) && structured is not null)
            {
                parsed = structured;
            }
            else
            {
                parsed = TryParseFallbackJson(typedResponse.Text);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Structured triage output could not be parsed; returning safe escalation result.");
            modelUsed = typedResponse?.ModelId ?? _options.Value.Primary.Model;
            usedFallback = IsFallback(typedResponse?.AdditionalProperties);
            parsed = BuildParseFailureEscalation();
        }

        sw.Stop();

        var latencyMs = typedResponse?.AdditionalProperties is not null &&
                        typedResponse.AdditionalProperties.TryGetValue(UsageMeteringChatClient.LatencyMsKey, out var rawLatency) &&
                        rawLatency is double measured
            ? measured
            : Math.Round(sw.Elapsed.TotalMilliseconds, 2);

        var guarded = ApplyDeterministicGuardrails(
            parsed,
            message,
            _options.Value.LowConfidenceThreshold,
            injectionAssessment.IsFlagged);

        return new TriageResponse(
            Result: guarded,
            PromptVersion: PromptRegistry.TriagePromptVersion,
            ModelUsed: modelUsed,
            UsedFallback: usedFallback,
            LatencyMs: latencyMs);
    }

    private TicketTriageResult TryParseFallbackJson(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            _logger.LogWarning("LLM returned empty response for triage; escalating to human review.");
            return BuildParseFailureEscalation();
        }

        var cleaned = StripMarkdownFences(rawText);
        try
        {
            var result = JsonSerializer.Deserialize<TicketTriageResult>(cleaned, JsonOptions);
            return result ?? BuildParseFailureEscalation();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Fallback JSON parse failed for triage response; escalating to human review.");
            return BuildParseFailureEscalation();
        }
    }

    private static TicketTriageResult ApplyDeterministicGuardrails(
        TicketTriageResult raw,
        string originalMessage,
        double confidenceThreshold,
        bool injectionFlagged)
    {
        var category = NormalizeEnumValue(raw.Category, AllowedCategories, "General");
        var priority = NormalizeEnumValue(raw.Priority, AllowedPriorities, "Medium");
        var confidence = double.IsNaN(raw.Confidence) || double.IsInfinity(raw.Confidence)
            ? 0.0
            : Math.Clamp(raw.Confidence, 0.0, 1.0);

        var reasons = new List<string>();
        if (!string.IsNullOrWhiteSpace(raw.EscalationReason))
        {
            reasons.Add(raw.EscalationReason.Trim());
        }

        if (confidence < confidenceThreshold)
        {
            reasons.Add($"Confidence {confidence:F2} is below threshold {confidenceThreshold:F2}.");
        }

        if (priority.Equals("Critical", StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add("Critical priority tickets always require human review.");
        }

        if (category.Equals("Security", StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add("Security category tickets always require human review.");
        }

        if (GdprRegex().IsMatch(originalMessage))
        {
            reasons.Add("GDPR/compliance request always requires human review.");
        }

        if (IsHighValueRefund(originalMessage, HighValueRefundThreshold))
        {
            reasons.Add($"High-value refund request (>= ${HighValueRefundThreshold:0}) always requires human review.");
        }

        if (injectionFlagged)
        {
            reasons.Add("Potential prompt-injection attempt detected; forced human review.");
        }

        var needsHumanReview = raw.NeedsHumanReview || reasons.Count > 0;
        var escalationReason = reasons.Count > 0 ? string.Join(" ", reasons.Distinct(StringComparer.Ordinal)) : null;

        return raw with
        {
            Category = category,
            Priority = priority,
            Confidence = Math.Round(confidence, 4),
            NeedsHumanReview = needsHumanReview,
            EscalationReason = escalationReason,
            SuggestedActions = raw.SuggestedActions.Count > 0
                ? raw.SuggestedActions.Take(5).ToList()
                : ["Route to support engineer for manual review."]
        };
    }

    private static TicketTriageResult BuildParseFailureEscalation() => new()
    {
        Category = "General",
        Priority = "Medium",
        Summary = "Automated triage output failed schema validation and was escalated safely.",
        SuggestedActions = ["Review the original customer message manually."],
        Confidence = 0.0,
        NeedsHumanReview = true,
        EscalationReason = "LLM output failed structured JSON validation."
    };

    private static string NormalizeEnumValue(string? value, HashSet<string> allowed, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var trimmed = value.Trim();
            foreach (var candidate in allowed)
            {
                if (candidate.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }

        return fallback;
    }

    private static string StripMarkdownFences(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = trimmed.IndexOf('\n');
            if (firstNewLine >= 0)
            {
                trimmed = trimmed[(firstNewLine + 1)..];
            }

            if (trimmed.EndsWith("```", StringComparison.Ordinal))
            {
                trimmed = trimmed[..^3];
            }
        }

        return trimmed.Trim();
    }

    private static bool IsHighValueRefund(string message, decimal threshold)
    {
        if (!RefundKeywordRegex().IsMatch(message))
        {
            return false;
        }

        foreach (Match match in CurrencyAmountRegex().Matches(message))
        {
            var rawAmount = match.Groups["amount"].Value;
            if (decimal.TryParse(
                    rawAmount,
                    NumberStyles.AllowThousands | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture,
                    out var parsedAmount)
                && parsedAmount >= threshold)
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"\bGDPR\b", RegexOptions.IgnoreCase)]
    private static partial Regex GdprRegex();

    [GeneratedRegex(@"\brefund(?:s|ed|ing)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex RefundKeywordRegex();

    [GeneratedRegex(
        @"(?:\$|€|£|\b(?:USD|EUR|GBP))\s*(?<amount>(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d{1,2})?)|(?<amount>(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d{1,2})?)\s*(?:\$|€|£|(?:USD|EUR|GBP|dollars?|euros?)\b)",
        RegexOptions.IgnoreCase)]
    private static partial Regex CurrencyAmountRegex();

    private static bool IsFallback(AdditionalPropertiesDictionary? props) =>
        props is not null &&
        props.TryGetValue(UsageMeteringChatClient.UsedFallbackKey, out var val) &&
        val is true;
}
