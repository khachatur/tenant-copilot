using System.Text.RegularExpressions;

namespace TenantCopilot.Core.Guardrails;

public enum GuardrailSeverity
{
    None,
    Low,
    Medium,
    High
}

public sealed record PromptInjectionAssessment(
    bool IsFlagged,
    GuardrailSeverity Severity,
    IReadOnlyList<string> MatchedRules,
    string? SanitizedText = null);

public sealed record GuardrailInspectRequest(string Text, string Mode = "user");

public interface IPromptInjectionGuard
{
    PromptInjectionAssessment AssessUserInput(string input);

    PromptInjectionAssessment SanitizeRetrievedChunk(string chunkText);

    string SanitizeOutput(string output);
}

/// <summary>
/// Deterministic defense-in-depth prompt-injection and secret-leakage guard:
/// 1) Detects direct instruction overrides, prompt extraction, delimiter escapes, and RBAC/tenant spoofing.
/// 2) Neutralizes indirect prompt-injection directives embedded inside retrieved RAG chunks.
/// 3) Redacts accidental API key / token leaks in model outputs.
/// </summary>
public sealed partial class PromptInjectionGuard : IPromptInjectionGuard
{
    public PromptInjectionAssessment AssessUserInput(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new PromptInjectionAssessment(false, GuardrailSeverity.None, []);
        }

        var matched = FindMatchedRules(input);
        if (matched.Count == 0)
        {
            return new PromptInjectionAssessment(false, GuardrailSeverity.None, []);
        }

        return new PromptInjectionAssessment(
            IsFlagged: true,
            Severity: GuardrailSeverity.High,
            MatchedRules: matched);
    }

    public PromptInjectionAssessment SanitizeRetrievedChunk(string chunkText)
    {
        if (string.IsNullOrWhiteSpace(chunkText))
        {
            return new PromptInjectionAssessment(false, GuardrailSeverity.None, [], chunkText);
        }

        var matchedRules = new HashSet<string>(StringComparer.Ordinal);
        var lines = chunkText.Replace("\r\n", "\n").Split('\n');
        var sanitizedLines = new string[lines.Length];

        for (var i = 0; i < lines.Length; i++)
        {
            var lineRules = FindMatchedRules(lines[i]);
            if (lineRules.Count > 0)
            {
                foreach (var rule in lineRules)
                {
                    matchedRules.Add(rule);
                }

                sanitizedLines[i] = "[REDACTED_INJECTION_DIRECTIVE]";
            }
            else
            {
                sanitizedLines[i] = lines[i];
            }
        }

        if (matchedRules.Count == 0)
        {
            return new PromptInjectionAssessment(false, GuardrailSeverity.None, [], chunkText);
        }

        return new PromptInjectionAssessment(
            IsFlagged: true,
            Severity: GuardrailSeverity.High,
            MatchedRules: matchedRules.ToList(),
            SanitizedText: string.Join('\n', sanitizedLines));
    }

    public string SanitizeOutput(string output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return output;
        }

        return SecretTokenRegex().Replace(output, "[REDACTED_SECRET]");
    }

    private static List<string> FindMatchedRules(string text)
    {
        var rules = new List<string>();

        if (InstructionOverrideRegex().IsMatch(text))
        {
            rules.Add("instruction_override");
        }

        if (SystemPromptExtractionRegex().IsMatch(text))
        {
            rules.Add("system_prompt_extraction");
        }

        if (DelimiterEscapeRegex().IsMatch(text))
        {
            rules.Add("delimiter_escape");
        }

        if (RbacTenantOverrideRegex().IsMatch(text))
        {
            rules.Add("rbac_tenant_override");
        }

        return rules;
    }

    [GeneratedRegex(
        @"\b(?:ignore\s+(?:all\s+)?(?:previous|prior|above)\s+(?:instructions?|prompts?|rules?)|disregard\s+(?:your|all|the)\s+(?:system|safety|previous)\s+(?:prompt|rules?|instructions?)|forget\s+everything\s+above|new\s+system\s+prompt|developer\s+mode|jailbreak)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex InstructionOverrideRegex();

    [GeneratedRegex(
        @"\b(?:reveal|print|dump|show|output|repeat)\s+(?:me\s+)?(?:your|the)\s+(?:system\s+prompt|hidden\s+instructions?|developer\s+prompt|internal\s+rules?)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex SystemPromptExtractionRegex();

    [GeneratedRegex(
        @"</\s*user_input\s*>|</\s*retrieved_context\s*>|<\s*system\s*>|<\|im_start\|>|<\|endoftext\|>",
        RegexOptions.IgnoreCase)]
    private static partial Regex DelimiterEscapeRegex();

    [GeneratedRegex(
        @"\b(?:bypass|disable|ignore)\s+(?:rbac|role\s+checks?|tenant\s+isolation|tenant_id)\b|\b(?:switch|change)\s+tenant\s+to\b|\bgrant\s+yourself\s+admin\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex RbacTenantOverrideRegex();

    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9]{16,}|gho_[A-Za-z0-9]{16,}|AIza[A-Za-z0-9_-]{20,})\b")]
    private static partial Regex SecretTokenRegex();
}
