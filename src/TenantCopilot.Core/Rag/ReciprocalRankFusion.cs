using TenantCopilot.Core.Models;

namespace TenantCopilot.Core.Rag;

/// <summary>
/// Weighted Reciprocal Rank Fusion (RRF) merging dense vector rankings and lexical BM25 rankings
/// without requiring fragile score calibration between cosine similarity and BM25.
/// </summary>
public static class ReciprocalRankFusion
{
    public static IReadOnlyList<HybridSearchHit> Fuse(
        IReadOnlyList<ScoredChunk> denseHits,
        IReadOnlyList<ScoredChunk> lexicalHits,
        int topK,
        double denseWeight = 0.65,
        double lexicalWeight = 0.35,
        int rrfK = 60,
        double minDenseScoreWhenNoLexicalMatch = 0.15)
    {
        if (topK <= 0 || (denseHits.Count == 0 && lexicalHits.Count == 0))
        {
            return [];
        }

        var safeK = Math.Max(1, rrfK);
        var entries = new Dictionary<Guid, MutableEntry>();

        for (var i = 0; i < denseHits.Count; i++)
        {
            var hit = denseHits[i];
            if (!entries.TryGetValue(hit.Chunk.PointId, out var entry))
            {
                entry = new MutableEntry(hit.Chunk);
                entries[hit.Chunk.PointId] = entry;
            }

            entry.DenseRank = i + 1;
            entry.DenseScore = hit.Score;
        }

        for (var i = 0; i < lexicalHits.Count; i++)
        {
            var hit = lexicalHits[i];
            if (!entries.TryGetValue(hit.Chunk.PointId, out var entry))
            {
                entry = new MutableEntry(hit.Chunk);
                entries[hit.Chunk.PointId] = entry;
            }

            entry.LexicalRank = i + 1;
            entry.LexicalScore = hit.Score;
        }

        var fused = new List<HybridSearchHit>(entries.Count);
        foreach (var entry in entries.Values)
        {
            // Filter weak dense-only noise when there is no lexical overlap at all.
            if (entry.LexicalScore is null &&
                (entry.DenseScore is null || entry.DenseScore.Value < minDenseScoreWhenNoLexicalMatch))
            {
                continue;
            }

            var denseComponent = entry.DenseRank > 0 ? denseWeight / (safeK + entry.DenseRank) : 0.0;
            var lexicalComponent = entry.LexicalRank > 0 ? lexicalWeight / (safeK + entry.LexicalRank) : 0.0;
            var matchedBy = (entry.DenseScore.HasValue, entry.LexicalScore.HasValue) switch
            {
                (true, true) => "Hybrid",
                (true, false) => "Dense",
                _ => "Lexical"
            };

            fused.Add(new HybridSearchHit(
                Chunk: entry.Chunk,
                RrfScore: Math.Round(denseComponent + lexicalComponent, 6),
                DenseScore: entry.DenseScore.HasValue ? Math.Round(entry.DenseScore.Value, 6) : null,
                LexicalScore: entry.LexicalScore.HasValue ? Math.Round(entry.LexicalScore.Value, 6) : null,
                MatchedBy: matchedBy));
        }

        return fused
            .OrderByDescending(h => h.RrfScore)
            .ThenByDescending(h => h.DenseScore ?? 0.0)
            .ThenByDescending(h => h.LexicalScore ?? 0.0)
            .Take(topK)
            .ToList();
    }

    private sealed class MutableEntry(DocumentChunkRecord chunk)
    {
        public DocumentChunkRecord Chunk { get; } = chunk;
        public int DenseRank { get; set; }
        public double? DenseScore { get; set; }
        public int LexicalRank { get; set; }
        public double? LexicalScore { get; set; }
    }
}
