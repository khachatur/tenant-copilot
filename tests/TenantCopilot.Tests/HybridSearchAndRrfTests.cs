using TenantCopilot.Core.Models;
using TenantCopilot.Core.Rag;

namespace TenantCopilot.Tests;

public sealed class HybridSearchAndRrfTests
{
    [Fact]
    public void Bm25_RanksExactEnterpriseIdentifierFirst()
    {
        var candidates = new List<DocumentChunkRecord>
        {
            CreateChunk("doc-general", "General API Guide", "The API returns standard HTTP status codes when limits are reached."),
            CreateChunk("doc-quota", "Quota Runbook", "When a customer hits ERR_QUOTA_429 on invoice INV-4421, increase their monthly burst tier."),
            CreateChunk("doc-billing", "Billing FAQ", "Monthly invoices are issued on the first day of each billing cycle.")
        };

        var ranked = Bm25Scorer.Rank("ERR_QUOTA_429 INV-4421", candidates, topK: 3);

        Assert.NotEmpty(ranked);
        Assert.Equal("doc-quota", ranked[0].Chunk.DocumentId);
        Assert.True(ranked[0].Score > 0);
    }

    [Fact]
    public void Rrf_CombinesDenseAndLexical_AndLabelsMatchedByHybrid()
    {
        var shared = CreateChunk("doc-both", "Runbook", "ERR_QUOTA_429 troubleshooting guide");
        var denseOnly = CreateChunk("doc-dense", "Overview", "Capacity management strategies");
        var lexicalOnly = CreateChunk("doc-lex", "Changelog", "Fixed ERR_QUOTA_429 reporting bug");

        var denseHits = new List<ScoredChunk>
        {
            new(denseOnly, 0.85),
            new(shared, 0.80)
        };

        var lexicalHits = new List<ScoredChunk>
        {
            new(shared, 4.2),
            new(lexicalOnly, 2.5)
        };

        var fused = ReciprocalRankFusion.Fuse(
            denseHits,
            lexicalHits,
            topK: 5,
            denseWeight: 0.65,
            lexicalWeight: 0.35,
            rrfK: 60,
            minDenseScoreWhenNoLexicalMatch: 0.15);

        Assert.Equal(3, fused.Count);
        Assert.Equal("doc-both", fused[0].Chunk.DocumentId);
        Assert.Equal("Hybrid", fused[0].MatchedBy);
        Assert.NotNull(fused[0].DenseScore);
        Assert.NotNull(fused[0].LexicalScore);

        var denseItem = fused.Single(h => h.Chunk.DocumentId == "doc-dense");
        Assert.Equal("Dense", denseItem.MatchedBy);

        var lexItem = fused.Single(h => h.Chunk.DocumentId == "doc-lex");
        Assert.Equal("Lexical", lexItem.MatchedBy);
    }

    [Fact]
    public void Rrf_FiltersWeakDenseOnlyNoise()
    {
        var noisy = CreateChunk("doc-noise", "Random", "Unrelated text");
        var strong = CreateChunk("doc-strong", "Policy", "Relevant policy");

        var denseHits = new List<ScoredChunk>
        {
            new(strong, 0.42),
            new(noisy, 0.08)
        };

        var fused = ReciprocalRankFusion.Fuse(
            denseHits,
            lexicalHits: [],
            topK: 5,
            minDenseScoreWhenNoLexicalMatch: 0.15);

        Assert.Single(fused);
        Assert.Equal("doc-strong", fused[0].Chunk.DocumentId);
    }

    private static DocumentChunkRecord CreateChunk(string docId, string title, string content) => new(
        PointId: MarkdownAwareTextChunker.CreateDeterministicPointId("acme", docId, 0),
        TenantId: "acme",
        DocumentId: docId,
        Title: title,
        SectionTitle: title,
        Source: null,
        ChunkIndex: 0,
        TotalChunks: 1,
        Content: content,
        AllowedRoles: ["*"],
        Tags: [],
        UploadedBy: "tester",
        CreatedAtUtc: DateTimeOffset.UtcNow,
        ContentHash: MarkdownAwareTextChunker.ComputeContentHash(content),
        Vector: []);
}
