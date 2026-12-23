using System.Text.RegularExpressions;
using TenantCopilot.Core.Models;

namespace TenantCopilot.Core.Rag;

/// <summary>
/// Okapi BM25 lexical scorer tuned for enterprise support RAG where exact identifiers
/// (e.g., ERR_QUOTA_429, INV-4421, SKU codes) must rank accurately alongside dense vectors.
/// </summary>
public static partial class Bm25Scorer
{
    private const double K1 = 1.5;
    private const double B = 0.75;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "for", "from", "has", "have",
        "in", "is", "it", "of", "on", "or", "that", "the", "this", "to", "was", "were", "with"
    };

    public static IReadOnlyList<string> Tokenize(string? text, bool preserveIdentifiers = true)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var tokens = new List<string>();
        foreach (Match match in TokenRegex().Matches(text))
        {
            var token = match.Value.ToLowerInvariant();
            if (token.Length <= 1 && !char.IsDigit(token[0]))
            {
                continue;
            }

            var hasSeparator = token.Contains('_') || token.Contains('-');
            if (hasSeparator && preserveIdentifiers)
            {
                tokens.Add(token);
                foreach (var part in token.Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.Length > 1 || char.IsDigit(part[0]))
                    {
                        if (!StopWords.Contains(part))
                        {
                            tokens.Add(part);
                        }
                    }
                }
            }
            else if (!StopWords.Contains(token))
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }

    public static IReadOnlyList<ScoredChunk> Rank(
        string query,
        IReadOnlyList<DocumentChunkRecord> candidates,
        int topK)
    {
        if (string.IsNullOrWhiteSpace(query) || candidates.Count == 0 || topK <= 0)
        {
            return [];
        }

        var queryTokens = Tokenize(query);
        if (queryTokens.Count == 0)
        {
            return [];
        }

        var uniqueQueryTerms = queryTokens.Distinct(StringComparer.Ordinal).ToList();

        // Build per-document term frequencies over Title + SectionTitle + Content.
        var docTermFreqs = new Dictionary<string, int>[candidates.Count];
        var docLengths = new int[candidates.Count];
        var docFreq = new Dictionary<string, int>(StringComparer.Ordinal);
        double totalLength = 0;

        for (var i = 0; i < candidates.Count; i++)
        {
            var chunk = candidates[i];
            var combinedText = $"{chunk.Title} {chunk.SectionTitle} {chunk.Content}";
            var tokens = Tokenize(combinedText);
            docLengths[i] = tokens.Count;
            totalLength += tokens.Count;

            var tf = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var token in tokens)
            {
                tf[token] = tf.GetValueOrDefault(token) + 1;
            }

            docTermFreqs[i] = tf;

            foreach (var term in uniqueQueryTerms)
            {
                if (tf.ContainsKey(term))
                {
                    docFreq[term] = docFreq.GetValueOrDefault(term) + 1;
                }
            }
        }

        var avgDocLength = Math.Max(1.0, totalLength / candidates.Count);
        var n = candidates.Count;
        var results = new List<ScoredChunk>();

        for (var i = 0; i < candidates.Count; i++)
        {
            var tf = docTermFreqs[i];
            var dl = docLengths[i];
            var score = 0.0;

            foreach (var term in uniqueQueryTerms)
            {
                if (!tf.TryGetValue(term, out var freq) || freq <= 0)
                {
                    continue;
                }

                var df = docFreq.GetValueOrDefault(term);
                // Standard Lucene/BM25+ smoothed non-negative IDF.
                var idf = Math.Log(1.0 + ((n - df + 0.5) / (df + 0.5)));
                var numerator = freq * (K1 + 1.0);
                var denominator = freq + K1 * (1.0 - B + B * (dl / avgDocLength));
                score += idf * (numerator / denominator);
            }

            if (score > 0.0)
            {
                results.Add(new ScoredChunk(candidates[i], Math.Round(score, 6)));
            }
        }

        return results
            .OrderByDescending(r => r.Score)
            .Take(topK)
            .ToList();
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+(?:[_-][\p{L}\p{N}]+)*")]
    private static partial Regex TokenRegex();
}
