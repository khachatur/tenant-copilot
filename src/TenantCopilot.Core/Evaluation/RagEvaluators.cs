using System.Text.RegularExpressions;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Rag;

namespace TenantCopilot.Core.Evaluation;

public sealed record GroundednessEvalResult(
    double Score,
    double CitationValidityRate,
    double ClaimSupportRatio,
    IReadOnlyList<string> UnsupportedClaims,
    IReadOnlyList<int> InvalidCitationIndices);

public sealed record RetrievalEvalResult(
    double RecallAtK,
    double PrecisionAtK,
    double Mrr);

/// <summary>
/// Deterministic, CI-friendly RAG evaluation metrics (groundedness, hallucination detection,
/// citation validity, Recall@K, Precision@K, MRR) usable in xUnit eval suites with zero LLM judge flake.
/// </summary>
public static partial class RagEvaluators
{
    public static GroundednessEvalResult EvaluateGroundedness(
        string answer,
        IReadOnlyList<RagCitation> citations,
        IReadOnlyList<string> sourceTexts)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return new GroundednessEvalResult(0.0, 0.0, 0.0, ["Empty answer"], []);
        }

        var combinedSources = string.Join('\n', sourceTexts);
        var sourceLower = combinedSources.ToLowerInvariant();
        var sourceTokens = Bm25Scorer.Tokenize(combinedSources).ToHashSet(StringComparer.Ordinal);

        // 1. Verify all inline [n] citation markers fall within 1..citations.Count.
        var markers = CitationMarkerRegex().Matches(answer)
            .Select(m => int.TryParse(m.Groups[1].Value, out var n) ? n : -1)
            .Distinct()
            .ToList();

        var invalidCitations = markers
            .Where(n => n < 1 || n > citations.Count)
            .OrderBy(n => n)
            .ToList();

        var citationValidityRate = markers.Count == 0
            ? (citations.Count == 0 ? 1.0 : 0.8)
            : (double)(markers.Count - invalidCitations.Count) / markers.Count;

        // 2. Check high-precision factual tokens (currency, percentages, enterprise codes).
        var unsupportedClaims = new List<string>();
        foreach (Match match in FactualTokenRegex().Matches(answer))
        {
            var token = match.Value.Trim();
            var normalizedToken = token.Replace(",", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
            var normalizedSource = sourceLower.Replace(",", string.Empty, StringComparison.Ordinal);

            if (!normalizedSource.Contains(normalizedToken, StringComparison.Ordinal))
            {
                unsupportedClaims.Add(token);
            }
        }

        unsupportedClaims = unsupportedClaims.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // 3. Measure lexical grounding of non-stopword answer terms (stripping demo boilerplate).
        var cleanedAnswer = answer
            .Replace("[Demo RAG Mode]", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("Based on the authorized tenant documents:", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("Additional context:", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("Based on", string.Empty, StringComparison.OrdinalIgnoreCase);

        var answerTokens = Bm25Scorer.Tokenize(cleanedAnswer).Distinct(StringComparer.Ordinal).ToList();
        var supportedCount = answerTokens.Count(t => sourceTokens.Contains(t));
        var claimSupportRatio = answerTokens.Count == 0
            ? 1.0
            : (double)supportedCount / answerTokens.Count;

        var rawScore = (0.45 * citationValidityRate) + (0.55 * claimSupportRatio);
        if (unsupportedClaims.Count > 0)
        {
            rawScore -= Math.Min(0.60, 0.35 * unsupportedClaims.Count);
        }

        if (invalidCitations.Count > 0)
        {
            rawScore -= Math.Min(0.45, 0.25 * invalidCitations.Count);
        }

        return new GroundednessEvalResult(
            Score: Math.Round(Math.Clamp(rawScore, 0.0, 1.0), 4),
            CitationValidityRate: Math.Round(citationValidityRate, 4),
            ClaimSupportRatio: Math.Round(claimSupportRatio, 4),
            UnsupportedClaims: unsupportedClaims,
            InvalidCitationIndices: invalidCitations);
    }

    public static RetrievalEvalResult EvaluateRetrieval(
        IReadOnlyList<string> retrievedDocIds,
        IReadOnlyList<string> expectedDocIds)
    {
        var expectedSet = expectedDocIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (expectedSet.Count == 0)
        {
            var abstainedCleanly = retrievedDocIds.Count == 0;
            return new RetrievalEvalResult(
                RecallAtK: abstainedCleanly ? 1.0 : 0.0,
                PrecisionAtK: abstainedCleanly ? 1.0 : 0.0,
                Mrr: abstainedCleanly ? 1.0 : 0.0);
        }

        var distinctRetrieved = retrievedDocIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctRetrieved.Count == 0)
        {
            return new RetrievalEvalResult(0.0, 0.0, 0.0);
        }

        var hits = distinctRetrieved.Count(id => expectedSet.Contains(id));
        var recall = (double)hits / expectedSet.Count;
        var precision = (double)hits / distinctRetrieved.Count;

        var mrr = 0.0;
        for (var i = 0; i < distinctRetrieved.Count; i++)
        {
            if (expectedSet.Contains(distinctRetrieved[i]))
            {
                mrr = 1.0 / (i + 1);
                break;
            }
        }

        return new RetrievalEvalResult(
            RecallAtK: Math.Round(recall, 4),
            PrecisionAtK: Math.Round(precision, 4),
            Mrr: Math.Round(mrr, 4));
    }

    [GeneratedRegex(@"\[(\d+)\]")]
    private static partial Regex CitationMarkerRegex();

    [GeneratedRegex(@"\$\s*(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d{1,2})?|\b\d+(?:\.\d+)?%|\bINV-\d+\b|\bERR_[A-Z0-9_]+\b|\bkey-[a-z0-9-]+\b", RegexOptions.IgnoreCase)]
    private static partial Regex FactualTokenRegex();
}
