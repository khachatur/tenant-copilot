using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Prompts;
using TenantCopilot.Core.Rag;

namespace TenantCopilot.Core.Services;

/// <summary>
/// Orchestrates Multi-Tenant Hybrid RAG:
/// - Reads TenantId, UserId, and Roles strictly from <see cref="ITenantContextAccessor"/>.
/// - Runs dense vector + BM25 lexical retrieval in parallel with mandatory tenant/RBAC filters.
/// - Fuses results via weighted Reciprocal Rank Fusion (RRF).
/// - Short-circuits without calling the LLM when no authorized context is retrieved.
/// - Validates inline [n] citations deterministically after generation.
/// </summary>
public sealed partial class RagService
{
    public const string NoAuthorizedContextModel = "none (no-authorized-context)";

    private readonly IDocumentChunker _chunker;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddingGenerator;
    private readonly IVectorStore _vectorStore;
    private readonly IChatClient _chatClient;
    private readonly ITenantContextAccessor _tenantAccessor;
    private readonly IOptions<RagOptions> _ragOptions;
    private readonly IOptions<AiProviderOptions> _aiOptions;

    public RagService(
        IDocumentChunker chunker,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        IVectorStore vectorStore,
        IChatClient chatClient,
        ITenantContextAccessor tenantAccessor,
        IOptions<RagOptions> ragOptions,
        IOptions<AiProviderOptions> aiOptions)
    {
        _chunker = chunker;
        _embeddingGenerator = embeddingGenerator;
        _vectorStore = vectorStore;
        _chatClient = chatClient;
        _tenantAccessor = tenantAccessor;
        _ragOptions = ragOptions;
        _aiOptions = aiOptions;
    }

    public async Task<IngestDocumentResponse> IngestAsync(
        IngestDocumentRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            throw new ArgumentException("Title is required.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Content))
        {
            throw new ArgumentException("Content is required.", nameof(request));
        }

        var documentId = string.IsNullOrWhiteSpace(request.DocumentId)
            ? $"doc-{Guid.NewGuid():N}"
            : request.DocumentId.Trim();

        var allowedRoles = RbacPolicy.NormalizeRoles(request.AllowedRoles);
        if (allowedRoles.Count == 0)
        {
            allowedRoles = [RbacPolicy.WildcardRole];
        }

        var tags = RbacPolicy.NormalizeRoles(request.Tags);
        var chunks = _chunker.Chunk(request.Content, request.Title);
        if (chunks.Count == 0)
        {
            throw new ArgumentException("Document content produced zero indexable chunks.", nameof(request));
        }

        var textsToEmbed = chunks
            .Select(c => string.IsNullOrWhiteSpace(c.SectionTitle)
                ? $"{request.Title}\n{c.Content}"
                : $"{request.Title} - {c.SectionTitle}\n{c.Content}")
            .ToList();

        var embeddings = await _embeddingGenerator.GenerateAsync(textsToEmbed, cancellationToken: cancellationToken);
        var now = DateTimeOffset.UtcNow;

        var records = chunks
            .Select((chunk, idx) => new DocumentChunkRecord(
                PointId: MarkdownAwareTextChunker.CreateDeterministicPointId(tenant.TenantId, documentId, chunk.ChunkIndex),
                TenantId: tenant.TenantId,
                DocumentId: documentId,
                Title: request.Title.Trim(),
                SectionTitle: chunk.SectionTitle,
                Source: string.IsNullOrWhiteSpace(request.Source) ? null : request.Source.Trim(),
                ChunkIndex: chunk.ChunkIndex,
                TotalChunks: chunks.Count,
                Content: chunk.Content,
                AllowedRoles: allowedRoles,
                Tags: tags,
                UploadedBy: tenant.UserId,
                CreatedAtUtc: now,
                ContentHash: chunk.ContentHash,
                Vector: embeddings[idx].Vector.ToArray()))
            .ToList();

        // Delete existing chunks for (tenantId, documentId) before upserting so shrunk documents never leave stale chunks.
        await _vectorStore.DeleteDocumentAsync(tenant.TenantId, documentId, cancellationToken);
        await _vectorStore.UpsertAsync(records, cancellationToken);

        return new IngestDocumentResponse(
            DocumentId: documentId,
            TenantId: tenant.TenantId,
            Title: request.Title.Trim(),
            ChunksIndexed: records.Count,
            AllowedRoles: allowedRoles,
            Tags: tags,
            VectorStoreProvider: _vectorStore.ProviderName,
            EmbeddingModel: embeddings.FirstOrDefault()?.ModelId ?? _ragOptions.Value.Embeddings.Model);
    }

    public async Task<RagSearchResponse> SearchAsync(
        RagSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            throw new ArgumentException("Query is required.", nameof(request));
        }

        var hits = await RetrieveHybridAsync(
            tenant.TenantId,
            effectiveRoles,
            request.Query,
            request.TopK,
            request.Tags,
            request.DocumentId,
            cancellationToken);

        var items = hits.Select(h => new RagSearchResultItem(
            DocumentId: h.Chunk.DocumentId,
            Title: h.Chunk.Title,
            SectionTitle: h.Chunk.SectionTitle,
            Source: h.Chunk.Source,
            ChunkIndex: h.Chunk.ChunkIndex,
            Content: h.Chunk.Content,
            Score: h.RrfScore,
            DenseScore: h.DenseScore,
            LexicalScore: h.LexicalScore,
            MatchedBy: h.MatchedBy,
            AllowedRoles: h.Chunk.AllowedRoles,
            Tags: h.Chunk.Tags)).ToList();

        return new RagSearchResponse(
            Query: request.Query.Trim(),
            TenantId: tenant.TenantId,
            EffectiveRoles: effectiveRoles,
            TotalHits: items.Count,
            Hits: items);
    }

    public async Task<RagQueryResponse> QueryAsync(
        RagQueryRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);
        if (string.IsNullOrWhiteSpace(request.Question))
        {
            throw new ArgumentException("Question is required.", nameof(request));
        }

        var sw = Stopwatch.StartNew();
        var hits = await RetrieveHybridAsync(
            tenant.TenantId,
            effectiveRoles,
            request.Question,
            request.TopK,
            request.Tags,
            request.DocumentId,
            cancellationToken);

        // Deterministic Zero-Context Fast Path: avoid hallucination and LLM spend when no authorized chunks exist.
        if (hits.Count == 0)
        {
            sw.Stop();
            return new RagQueryResponse(
                Answer: "I could not find any authorized documents in your tenant knowledge base matching this question.",
                Grounded: false,
                Citations: [],
                RetrievedChunks: 0,
                PromptVersion: PromptRegistry.RagPromptVersion,
                ModelUsed: NoAuthorizedContextModel,
                UsedFallback: false,
                LatencyMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                TenantId: tenant.TenantId,
                EffectiveRoles: effectiveRoles);
        }

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, PromptRegistry.RagSystemPrompt),
            new(ChatRole.User, PromptRegistry.BuildRagUserPrompt(request.Question, hits))
        };

        var chatOptions = new ChatOptions
        {
            Temperature = _aiOptions.Value.Temperature,
            MaxOutputTokens = _aiOptions.Value.MaxOutputTokens
        };

        var response = await _chatClient.GetResponseAsync(messages, chatOptions, cancellationToken);
        sw.Stop();

        var answer = string.IsNullOrWhiteSpace(response.Text)
            ? "Unable to generate a grounded response from the retrieved context."
            : response.Text.Trim();

        var citations = ExtractVerifiedCitations(answer, hits);
        var usedFallback = response.AdditionalProperties is not null &&
                           response.AdditionalProperties.TryGetValue(UsageMeteringChatClient.UsedFallbackKey, out var fb) &&
                           fb is true;

        var latencyMs = response.AdditionalProperties is not null &&
                        response.AdditionalProperties.TryGetValue(UsageMeteringChatClient.LatencyMsKey, out var rawLatency) &&
                        rawLatency is double measured
            ? measured
            : Math.Round(sw.Elapsed.TotalMilliseconds, 2);

        return new RagQueryResponse(
            Answer: answer,
            Grounded: true,
            Citations: citations,
            RetrievedChunks: hits.Count,
            PromptVersion: PromptRegistry.RagPromptVersion,
            ModelUsed: response.ModelId ?? _aiOptions.Value.Primary.Model,
            UsedFallback: usedFallback,
            LatencyMs: latencyMs,
            TenantId: tenant.TenantId,
            EffectiveRoles: effectiveRoles);
    }

    public Task<IReadOnlyList<DocumentSummary>> ListDocumentsAsync(CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);
        return _vectorStore.ListDocumentsAsync(tenant.TenantId, effectiveRoles, cancellationToken);
    }

    public Task DeleteDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        if (string.IsNullOrWhiteSpace(documentId))
        {
            throw new ArgumentException("DocumentId is required.", nameof(documentId));
        }

        return _vectorStore.DeleteDocumentAsync(tenant.TenantId, documentId.Trim(), cancellationToken);
    }

    private async Task<IReadOnlyList<HybridSearchHit>> RetrieveHybridAsync(
        string tenantId,
        IReadOnlyList<string> effectiveRoles,
        string query,
        int? requestedTopK,
        IReadOnlyList<string>? tags,
        string? documentId,
        CancellationToken cancellationToken)
    {
        if (effectiveRoles.Count == 0)
        {
            return [];
        }

        var searchConfig = _ragOptions.Value.Search;
        var maxTopK = Math.Max(1, searchConfig.MaxTopK);
        var topK = Math.Clamp(requestedTopK ?? searchConfig.DefaultTopK, 1, maxTopK);
        var candidatePool = Math.Min(maxTopK * 2, Math.Max(topK * 3, 10));

        var filter = new RetrievalFilter(
            TenantId: tenantId,
            UserRoles: effectiveRoles,
            Tags: RbacPolicy.NormalizeRoles(tags),
            DocumentId: string.IsNullOrWhiteSpace(documentId) ? null : documentId.Trim());

        var queryEmbedding = await _embeddingGenerator.GenerateAsync([query.Trim()], cancellationToken: cancellationToken);
        var queryVector = queryEmbedding[0].Vector;

        var denseTask = _vectorStore.SearchDenseAsync(queryVector, filter, candidatePool, cancellationToken);
        var lexicalTask = _vectorStore.SearchLexicalAsync(query.Trim(), filter, candidatePool, cancellationToken);

        await Task.WhenAll(denseTask, lexicalTask);

        return ReciprocalRankFusion.Fuse(
            denseHits: denseTask.Result,
            lexicalHits: lexicalTask.Result,
            topK: topK,
            denseWeight: searchConfig.DenseWeight,
            lexicalWeight: searchConfig.LexicalWeight,
            rrfK: searchConfig.RrfK,
            minDenseScoreWhenNoLexicalMatch: searchConfig.MinDenseScoreWhenNoLexicalMatch);
    }

    private static IReadOnlyList<RagCitation> ExtractVerifiedCitations(string answer, IReadOnlyList<HybridSearchHit> hits)
    {
        var referencedIndices = CitationMarkerRegex()
            .Matches(answer)
            .Select(m => int.TryParse(m.Groups[1].Value, out var n) ? n : -1)
            .Where(n => n >= 1 && n <= hits.Count)
            .Distinct()
            .OrderBy(n => n)
            .ToList();

        // If the LLM omitted inline markers despite grounded context, expose the retrieved sources deterministically.
        var targetIndices = referencedIndices.Count > 0
            ? referencedIndices
            : Enumerable.Range(1, hits.Count).ToList();

        return targetIndices
            .Select(idx =>
            {
                var hit = hits[idx - 1];
                var snippet = hit.Chunk.Content.Length <= 240
                    ? hit.Chunk.Content
                    : hit.Chunk.Content[..240].TrimEnd() + "...";

                return new RagCitation(
                    Index: idx,
                    DocumentId: hit.Chunk.DocumentId,
                    Title: hit.Chunk.Title,
                    SectionTitle: hit.Chunk.SectionTitle,
                    Source: hit.Chunk.Source,
                    ChunkIndex: hit.Chunk.ChunkIndex,
                    Snippet: snippet,
                    Score: hit.RrfScore,
                    DenseScore: hit.DenseScore,
                    LexicalScore: hit.LexicalScore,
                    MatchedBy: hit.MatchedBy);
            })
            .ToList();
    }

    private TenantContext RequireTenantContext()
    {
        var current = _tenantAccessor.Current;
        if (current is null || string.IsNullOrWhiteSpace(current.TenantId))
        {
            throw new InvalidOperationException("Active TenantContext is required for RAG operations.");
        }

        return current;
    }

    [GeneratedRegex(@"\[(\d+)\]")]
    private static partial Regex CitationMarkerRegex();
}
