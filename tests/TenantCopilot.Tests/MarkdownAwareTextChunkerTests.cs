using TenantCopilot.Core.Rag;

namespace TenantCopilot.Tests;

public sealed class MarkdownAwareTextChunkerTests
{
    [Fact]
    public void SplitsByMarkdownHeadings_AndPreservesSectionTitles()
    {
        const string markdown = """
            # Authentication
            Use OAuth2 bearer tokens for all API calls. Tokens expire after 60 minutes.

            ## Token Rotation
            Rotate signing keys every 90 days using the admin API endpoint.

            ### Emergency Revocation
            Revoke compromised sessions immediately from the security dashboard.
            """;

        var chunker = new MarkdownAwareTextChunker(chunkSizeChars: 400, chunkOverlapChars: 60, minChunkChars: 10);
        var chunks = chunker.Chunk(markdown, fallbackTitle: "Security Guide");

        Assert.Equal(3, chunks.Count);
        Assert.Equal("Authentication", chunks[0].SectionTitle);
        Assert.Equal("Token Rotation", chunks[1].SectionTitle);
        Assert.Equal("Emergency Revocation", chunks[2].SectionTitle);
        Assert.All(chunks, c => Assert.False(string.IsNullOrWhiteSpace(c.ContentHash)));
        Assert.Equal([0, 1, 2], chunks.Select(c => c.ChunkIndex).ToArray());
    }

    [Fact]
    public void PacksLongSectionWithOverlap()
    {
        var paragraphs = Enumerable.Range(1, 6)
            .Select(i => $"Paragraph {i} explains enterprise multi-tenant vector indexing policy rule number {i} clearly.")
            .ToList();
        var content = "# Indexing\n\n" + string.Join("\n\n", paragraphs);

        var chunker = new MarkdownAwareTextChunker(chunkSizeChars: 200, chunkOverlapChars: 60, minChunkChars: 20);
        var chunks = chunker.Chunk(content);

        Assert.True(chunks.Count >= 3);
        Assert.All(chunks, c => Assert.Equal("Indexing", c.SectionTitle));
        // Consecutive chunks share overlapping text from the previous chunk's tail.
        var overlapDetected = false;
        for (var i = 1; i < chunks.Count; i++)
        {
            var prevWords = chunks[i - 1].Content.Split(' ', StringSplitOptions.RemoveEmptyEntries).TakeLast(3).ToArray();
            if (prevWords.Any(w => chunks[i].Content.Contains(w, StringComparison.Ordinal)))
            {
                overlapDetected = true;
                break;
            }
        }

        Assert.True(overlapDetected);
    }

    [Fact]
    public void HandlesGiantSingleTokenParagraph_WithoutInfiniteLoop()
    {
        var giant = new string('X', 2_500);
        var chunker = new MarkdownAwareTextChunker(chunkSizeChars: 200, chunkOverlapChars: 50, minChunkChars: 10);

        var chunks = chunker.Chunk(giant, fallbackTitle: "Blob");

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(c.Content.Length <= 200));
        Assert.All(chunks, c => Assert.Equal("Blob", c.SectionTitle));
    }

    [Fact]
    public void CreateDeterministicPointId_IsStableAndTenantScoped()
    {
        var id1 = MarkdownAwareTextChunker.CreateDeterministicPointId("tenant-a", "doc-1", 0);
        var id2 = MarkdownAwareTextChunker.CreateDeterministicPointId("tenant-a", "doc-1", 0);
        var otherTenant = MarkdownAwareTextChunker.CreateDeterministicPointId("tenant-b", "doc-1", 0);
        var otherChunk = MarkdownAwareTextChunker.CreateDeterministicPointId("tenant-a", "doc-1", 1);

        Assert.Equal(id1, id2);
        Assert.NotEqual(id1, otherTenant);
        Assert.NotEqual(id1, otherChunk);
    }
}
