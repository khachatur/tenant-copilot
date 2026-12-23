namespace TenantCopilot.Core.Models;

public sealed record DocumentChunkRecord(
    Guid PointId,
    string TenantId,
    string DocumentId,
    string Title,
    string? SectionTitle,
    string? Source,
    int ChunkIndex,
    int TotalChunks,
    string Content,
    IReadOnlyList<string> AllowedRoles,
    IReadOnlyList<string> Tags,
    string UploadedBy,
    DateTimeOffset CreatedAtUtc,
    string ContentHash,
    float[] Vector);

public sealed record RetrievalFilter(
    string TenantId,
    IReadOnlyList<string> UserRoles,
    IReadOnlyList<string>? Tags = null,
    string? DocumentId = null);

public sealed record ScoredChunk(
    DocumentChunkRecord Chunk,
    double Score);

public sealed record HybridSearchHit(
    DocumentChunkRecord Chunk,
    double RrfScore,
    double? DenseScore,
    double? LexicalScore,
    string MatchedBy);

public sealed record IngestDocumentRequest(
    string Title,
    string Content,
    string? DocumentId = null,
    IReadOnlyList<string>? AllowedRoles = null,
    string? Source = null,
    IReadOnlyList<string>? Tags = null);

public sealed record IngestDocumentResponse(
    string DocumentId,
    string TenantId,
    string Title,
    int ChunksIndexed,
    IReadOnlyList<string> AllowedRoles,
    IReadOnlyList<string> Tags,
    string VectorStoreProvider,
    string EmbeddingModel);

public sealed record DocumentSummary(
    string DocumentId,
    string Title,
    string? Source,
    int ChunkCount,
    IReadOnlyList<string> AllowedRoles,
    IReadOnlyList<string> Tags,
    DateTimeOffset CreatedAtUtc);

public sealed record RagSearchRequest(
    string Query,
    int? TopK = null,
    IReadOnlyList<string>? Tags = null,
    string? DocumentId = null);

public sealed record RagSearchResultItem(
    string DocumentId,
    string Title,
    string? SectionTitle,
    string? Source,
    int ChunkIndex,
    string Content,
    double Score,
    double? DenseScore,
    double? LexicalScore,
    string MatchedBy,
    IReadOnlyList<string> AllowedRoles,
    IReadOnlyList<string> Tags);

public sealed record RagSearchResponse(
    string Query,
    string TenantId,
    IReadOnlyList<string> EffectiveRoles,
    int TotalHits,
    IReadOnlyList<RagSearchResultItem> Hits);

public sealed record RagQueryRequest(
    string Question,
    int? TopK = null,
    IReadOnlyList<string>? Tags = null,
    string? DocumentId = null);

public sealed record RagCitation(
    int Index,
    string DocumentId,
    string Title,
    string? SectionTitle,
    string? Source,
    int ChunkIndex,
    string Snippet,
    double Score,
    double? DenseScore,
    double? LexicalScore,
    string MatchedBy);

public sealed record RagQueryResponse(
    string Answer,
    bool Grounded,
    IReadOnlyList<RagCitation> Citations,
    int RetrievedChunks,
    string PromptVersion,
    string ModelUsed,
    bool UsedFallback,
    double LatencyMs,
    string TenantId,
    IReadOnlyList<string> EffectiveRoles);
