using System.Collections.Concurrent;
using System.Numerics.Tensors;
using TenantCopilot.Core.Models;

namespace TenantCopilot.Core.Rag;

/// <summary>
/// Thread-safe in-memory vector store implementing the exact same pre-filtered multi-tenant
/// and fail-closed RBAC semantics as <see cref="QdrantVectorStore"/>.
/// </summary>
public sealed class InMemoryVectorStore : IVectorStore
{
    private readonly ConcurrentDictionary<Guid, DocumentChunkRecord> _chunks = new();

    public string ProviderName => "InMemory";

    public Task EnsureCollectionAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task UpsertAsync(IReadOnlyList<DocumentChunkRecord> chunks, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var chunk in chunks)
        {
            RbacPolicy.ValidateTenantId(chunk.TenantId);
            if (string.IsNullOrWhiteSpace(chunk.DocumentId))
            {
                throw new ArgumentException("DocumentId is required for upsert.", nameof(chunks));
            }

            var normalizedChunk = chunk with
            {
                AllowedRoles = RbacPolicy.NormalizeRoles(chunk.AllowedRoles),
                Tags = RbacPolicy.NormalizeRoles(chunk.Tags)
            };

            _chunks[normalizedChunk.PointId] = normalizedChunk;
        }

        return Task.CompletedTask;
    }

    public Task DeleteDocumentAsync(string tenantId, string documentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RbacPolicy.ValidateTenantId(tenantId);

        if (string.IsNullOrWhiteSpace(documentId))
        {
            return Task.CompletedTask;
        }

        foreach (var kvp in _chunks)
        {
            if (string.Equals(kvp.Value.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(kvp.Value.DocumentId, documentId, StringComparison.Ordinal))
            {
                _chunks.TryRemove(kvp.Key, out _);
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ScoredChunk>> SearchDenseAsync(
        ReadOnlyMemory<float> queryVector,
        RetrievalFilter filter,
        int topK,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RbacPolicy.ValidateTenantId(filter.TenantId);

        if (topK <= 0 || queryVector.IsEmpty)
        {
            return Task.FromResult<IReadOnlyList<ScoredChunk>>([]);
        }

        var authorized = GetAuthorizedChunks(filter);
        if (authorized.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<ScoredChunk>>([]);
        }

        var querySpan = queryVector.Span;
        var scored = new List<ScoredChunk>(authorized.Count);
        foreach (var chunk in authorized)
        {
            if (chunk.Vector.Length != querySpan.Length)
            {
                continue;
            }

            var similarity = TensorPrimitives.CosineSimilarity(querySpan, chunk.Vector.AsSpan());
            if (!float.IsNaN(similarity) && !float.IsInfinity(similarity) && similarity > 0f)
            {
                scored.Add(new ScoredChunk(chunk, Math.Round(similarity, 6)));
            }
        }

        IReadOnlyList<ScoredChunk> results = scored
            .OrderByDescending(s => s.Score)
            .Take(topK)
            .ToList();

        return Task.FromResult(results);
    }

    public Task<IReadOnlyList<ScoredChunk>> SearchLexicalAsync(
        string query,
        RetrievalFilter filter,
        int topK,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RbacPolicy.ValidateTenantId(filter.TenantId);

        if (topK <= 0 || string.IsNullOrWhiteSpace(query))
        {
            return Task.FromResult<IReadOnlyList<ScoredChunk>>([]);
        }

        var authorized = GetAuthorizedChunks(filter);
        if (authorized.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<ScoredChunk>>([]);
        }

        return Task.FromResult(Bm25Scorer.Rank(query, authorized, topK));
    }

    public Task<IReadOnlyList<DocumentSummary>> ListDocumentsAsync(
        string tenantId,
        IReadOnlyCollection<string> userRoles,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RbacPolicy.ValidateTenantId(tenantId);

        var normalizedRoles = RbacPolicy.NormalizeRoles(userRoles);
        if (normalizedRoles.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<DocumentSummary>>([]);
        }

        IReadOnlyList<DocumentSummary> docs = _chunks.Values
            .Where(c =>
                string.Equals(c.TenantId, tenantId, StringComparison.Ordinal) &&
                RbacPolicy.IsAuthorized(c.AllowedRoles, normalizedRoles))
            .GroupBy(c => c.DocumentId, StringComparer.Ordinal)
            .Select(g =>
            {
                var first = g.OrderBy(c => c.ChunkIndex).First();
                return new DocumentSummary(
                    DocumentId: first.DocumentId,
                    Title: first.Title,
                    Source: first.Source,
                    ChunkCount: g.Count(),
                    AllowedRoles: first.AllowedRoles,
                    Tags: first.Tags,
                    CreatedAtUtc: g.Max(c => c.CreatedAtUtc));
            })
            .OrderByDescending(d => d.CreatedAtUtc)
            .ToList();

        return Task.FromResult(docs);
    }

    public Task<DocumentAccessInfo?> GetDocumentAccessInfoAsync(
        string tenantId,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RbacPolicy.ValidateTenantId(tenantId);

        if (string.IsNullOrWhiteSpace(documentId))
        {
            return Task.FromResult<DocumentAccessInfo?>(null);
        }

        var matching = _chunks.Values
            .Where(c =>
                string.Equals(c.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(c.DocumentId, documentId, StringComparison.Ordinal))
            .OrderBy(c => c.ChunkIndex)
            .ToList();

        if (matching.Count == 0)
        {
            return Task.FromResult<DocumentAccessInfo?>(null);
        }

        var first = matching[0];
        return Task.FromResult<DocumentAccessInfo?>(new DocumentAccessInfo(
            DocumentId: first.DocumentId,
            AllowedRoles: first.AllowedRoles,
            DocumentFingerprint: first.DocumentFingerprint,
            ChunkCount: matching.Count));
    }

    private List<DocumentChunkRecord> GetAuthorizedChunks(RetrievalFilter filter)
    {
        var normalizedRoles = RbacPolicy.NormalizeRoles(filter.UserRoles);
        if (normalizedRoles.Count == 0)
        {
            return [];
        }

        var normalizedTags = RbacPolicy.NormalizeRoles(filter.Tags);
        var sourcePrefix = string.IsNullOrWhiteSpace(filter.SourcePrefix) ? null : filter.SourcePrefix.Trim();

        return _chunks.Values
            .Where(c =>
            {
                if (!string.Equals(c.TenantId, filter.TenantId, StringComparison.Ordinal))
                {
                    return false;
                }

                if (!RbacPolicy.IsAuthorized(c.AllowedRoles, normalizedRoles))
                {
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(filter.DocumentId) &&
                    !string.Equals(c.DocumentId, filter.DocumentId, StringComparison.Ordinal))
                {
                    return false;
                }

                if (sourcePrefix is not null &&
                    (string.IsNullOrWhiteSpace(c.Source) ||
                     !c.Source.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                if (normalizedTags.Count > 0 &&
                    !c.Tags.Any(t => normalizedTags.Contains(RbacPolicy.NormalizeRole(t), StringComparer.Ordinal)))
                {
                    return false;
                }

                return true;
            })
            .ToList();
    }
}
