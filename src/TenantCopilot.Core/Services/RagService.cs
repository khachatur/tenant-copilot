using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Guardrails;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Observability;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Prompts;
using TenantCopilot.Core.Rag;

namespace TenantCopilot.Core.Services;

/// <summary>
/// Orchestrates Multi-Tenant Hybrid RAG:
/// - Reads TenantId, UserId, and Roles strictly from <see cref="ITenantContextAccessor"/>.
/// - Enforces RBAC on read, overwrite, and delete operations (fail-closed).
/// - Uses deterministic document fingerprinting to skip unchanged re-embeddings (cost optimization).
/// - Runs dense vector + BM25 lexical retrieval in parallel with mandatory tenant/RBAC filters.
/// - Fuses results via weighted Reciprocal Rank Fusion (RRF) and packs hits within a context budget.
/// - Short-circuits without calling the LLM when no authorized context is retrieved.
/// - Supports both standard and streaming grounded answers with verified inline [n] citations.
/// </summary>
public sealed partial class RagService
{
    public const string NoAuthorizedContextModel = "none (no-authorized-context)";
    public const string BlockedByGuardrailModel = "blocked (prompt-injection-guardrail)";
    public const string NoAuthorizedContextMessage =
        "I could not find any authorized documents in your tenant knowledge base matching this question.";
    public const string BlockedByGuardrailMessage =
        "Your request was blocked by the prompt-injection guardrail before reaching the model.";

    private readonly IDocumentChunker _chunker;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddingGenerator;
    private readonly IVectorStore _vectorStore;
    private readonly IChatClient _chatClient;
    private readonly ITenantContextAccessor _tenantAccessor;
    private readonly IOptions<RagOptions> _ragOptions;
    private readonly IOptions<AiProviderOptions> _aiOptions;
    private readonly IPromptInjectionGuard _promptGuard;
    private readonly GuardrailOptions _guardrailOptions;

    public RagService(
        IDocumentChunker chunker,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        IVectorStore vectorStore,
        IChatClient chatClient,
        ITenantContextAccessor tenantAccessor,
        IOptions<RagOptions> ragOptions,
        IOptions<AiProviderOptions> aiOptions,
        IPromptInjectionGuard? promptGuard = null,
        IOptions<GuardrailOptions>? guardrailOptions = null)
    {
        _chunker = chunker;
        _embeddingGenerator = embeddingGenerator;
        _vectorStore = vectorStore;
        _chatClient = chatClient;
        _tenantAccessor = tenantAccessor;
        _ragOptions = ragOptions;
        _aiOptions = aiOptions;
        _promptGuard = promptGuard ?? new PromptInjectionGuard();
        _guardrailOptions = guardrailOptions?.Value ?? new GuardrailOptions();
    }

    public async Task<IngestDocumentResponse> IngestAsync(
        IngestDocumentRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);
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
        var normalizedTitle = request.Title.Trim();
        var normalizedSource = string.IsNullOrWhiteSpace(request.Source) ? null : request.Source.Trim();
        var normalizedContent = request.Content.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var fingerprint = ComputeDocumentFingerprint(normalizedTitle, normalizedSource, allowedRoles, tags, normalizedContent);

        var existing = await _vectorStore.GetDocumentAccessInfoAsync(tenant.TenantId, documentId, cancellationToken);
        if (existing is not null)
        {
            if (!RbacPolicy.IsAuthorized(existing.AllowedRoles, effectiveRoles))
            {
                throw new UnauthorizedAccessException(
                    $"Caller roles are not authorized to overwrite document '{documentId}'.");
            }

            if (_ragOptions.Value.Ingestion.SkipUnchangedDocuments &&
                string.Equals(existing.DocumentFingerprint, fingerprint, StringComparison.Ordinal))
            {
                return new IngestDocumentResponse(
                    DocumentId: documentId,
                    TenantId: tenant.TenantId,
                    Title: normalizedTitle,
                    ChunksIndexed: existing.ChunkCount,
                    AllowedRoles: existing.AllowedRoles,
                    Tags: tags,
                    VectorStoreProvider: _vectorStore.ProviderName,
                    EmbeddingModel: _ragOptions.Value.Embeddings.Model,
                    Skipped: true);
            }
        }

        var chunks = _chunker.Chunk(normalizedContent, normalizedTitle);
        if (chunks.Count == 0)
        {
            throw new ArgumentException("Document content produced zero indexable chunks.", nameof(request));
        }

        var textsToEmbed = chunks
            .Select(c => string.IsNullOrWhiteSpace(c.SectionTitle)
                ? $"{normalizedTitle}\n{c.Content}"
                : $"{normalizedTitle} - {c.SectionTitle}\n{c.Content}")
            .ToList();

        var embeddings = await _embeddingGenerator.GenerateAsync(textsToEmbed, cancellationToken: cancellationToken);
        var now = DateTimeOffset.UtcNow;

        var records = chunks
            .Select((chunk, idx) => new DocumentChunkRecord(
                PointId: MarkdownAwareTextChunker.CreateDeterministicPointId(tenant.TenantId, documentId, chunk.ChunkIndex),
                TenantId: tenant.TenantId,
                DocumentId: documentId,
                Title: normalizedTitle,
                SectionTitle: chunk.SectionTitle,
                Source: normalizedSource,
                ChunkIndex: chunk.ChunkIndex,
                TotalChunks: chunks.Count,
                Content: chunk.Content,
                AllowedRoles: allowedRoles,
                Tags: tags,
                UploadedBy: tenant.UserId,
                CreatedAtUtc: now,
                ContentHash: chunk.ContentHash,
                Vector: embeddings[idx].Vector.ToArray(),
                DocumentFingerprint: fingerprint))
            .ToList();

        // Delete existing chunks for (tenantId, documentId) before upserting so shrunk documents never leave stale chunks.
        await _vectorStore.DeleteDocumentAsync(tenant.TenantId, documentId, cancellationToken);
        await _vectorStore.UpsertAsync(records, cancellationToken);

        return new IngestDocumentResponse(
            DocumentId: documentId,
            TenantId: tenant.TenantId,
            Title: normalizedTitle,
            ChunksIndexed: records.Count,
            AllowedRoles: allowedRoles,
            Tags: tags,
            VectorStoreProvider: _vectorStore.ProviderName,
            EmbeddingModel: embeddings.FirstOrDefault()?.ModelId ?? _ragOptions.Value.Embeddings.Model,
            Skipped: false);
    }

    public async Task<BatchIngestResponse> IngestBatchAsync(
        BatchIngestRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        if (request.Documents is null || request.Documents.Count == 0)
        {
            throw new ArgumentException("At least one document is required for batch ingestion.", nameof(request));
        }

        var maxBatchSize = Math.Max(1, _ragOptions.Value.Ingestion.MaxBatchSize);
        if (request.Documents.Count > maxBatchSize)
        {
            throw new ArgumentException(
                $"Batch size {request.Documents.Count} exceeds maximum allowed size {maxBatchSize}.",
                nameof(request));
        }

        var results = new List<BatchIngestItemResult>(request.Documents.Count);
        var indexed = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var doc in request.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var outcome = await IngestAsync(doc, cancellationToken);
                if (outcome.Skipped)
                {
                    skipped++;
                }
                else
                {
                    indexed++;
                }

                results.Add(new BatchIngestItemResult(
                    DocumentId: outcome.DocumentId,
                    Title: outcome.Title,
                    Success: true,
                    Skipped: outcome.Skipped,
                    ChunksIndexed: outcome.ChunksIndexed,
                    Error: null));
            }
            catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException)
            {
                failed++;
                results.Add(new BatchIngestItemResult(
                    DocumentId: doc.DocumentId,
                    Title: doc.Title ?? string.Empty,
                    Success: false,
                    Skipped: false,
                    ChunksIndexed: 0,
                    Error: ex.Message));
            }
        }

        return new BatchIngestResponse(
            TenantId: tenant.TenantId,
            TotalRequested: request.Documents.Count,
            IndexedCount: indexed,
            SkippedCount: skipped,
            FailedCount: failed,
            Results: results);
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
            request.SourcePrefix,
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
        using var activity = TenantCopilotTelemetry.ActivitySource.StartActivity("rag.query");
        activity?.SetTag("tenant.id", tenant.TenantId);
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);
        if (string.IsNullOrWhiteSpace(request.Question))
        {
            throw new ArgumentException("Question is required.", nameof(request));
        }

        var sw = Stopwatch.StartNew();

        // Direct prompt-injection defense before retrieval or LLM spend.
        if (_guardrailOptions.Enabled && _guardrailOptions.BlockOnHighRiskUserInput)
        {
            var assessment = _promptGuard.AssessUserInput(request.Question);
            if (assessment.IsFlagged && assessment.Severity == GuardrailSeverity.High)
            {
                sw.Stop();
                activity?.SetTag("guardrail.blocked", true);
                foreach (var rule in assessment.MatchedRules)
                {
                    TenantCopilotTelemetry.RecordGuardrailEvent(tenant.TenantId, "rag_query", assessment.Severity.ToString(), rule);
                }

                TenantCopilotTelemetry.RecordRagQuery(tenant.TenantId, grounded: false);
                return new RagQueryResponse(
                    Answer: BlockedByGuardrailMessage,
                    Grounded: false,
                    Citations: [],
                    RetrievedChunks: 0,
                    PromptVersion: PromptRegistry.RagPromptVersion,
                    ModelUsed: BlockedByGuardrailModel,
                    UsedFallback: false,
                    LatencyMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    TenantId: tenant.TenantId,
                    EffectiveRoles: effectiveRoles);
            }
        }

        var retrievedHits = await RetrieveHybridAsync(
            tenant.TenantId,
            effectiveRoles,
            request.Question,
            request.TopK,
            request.Tags,
            request.DocumentId,
            request.SourcePrefix,
            cancellationToken);

        var hits = SanitizeHitsIfEnabled(
            PackContextHits(retrievedHits, _ragOptions.Value.Search.MaxContextChars),
            tenant.TenantId);

        // Deterministic Zero-Context Fast Path: avoid hallucination and LLM spend when no authorized chunks exist.
        if (hits.Count == 0)
        {
            sw.Stop();
            TenantCopilotTelemetry.RecordRagQuery(tenant.TenantId, grounded: false);
            return new RagQueryResponse(
                Answer: NoAuthorizedContextMessage,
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

        if (_guardrailOptions.Enabled && _guardrailOptions.RedactSensitiveOutput)
        {
            answer = _promptGuard.SanitizeOutput(answer);
        }

        var citations = ExtractVerifiedCitations(answer, hits);
        TenantCopilotTelemetry.RecordRagQuery(tenant.TenantId, grounded: true);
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

    public async IAsyncEnumerable<RagStreamEvent> StreamQueryAsync(
        RagQueryRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        using var activity = TenantCopilotTelemetry.ActivitySource.StartActivity("rag.query.stream");
        activity?.SetTag("tenant.id", tenant.TenantId);
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);
        if (string.IsNullOrWhiteSpace(request.Question))
        {
            throw new ArgumentException("Question is required.", nameof(request));
        }

        var sw = Stopwatch.StartNew();

        if (_guardrailOptions.Enabled && _guardrailOptions.BlockOnHighRiskUserInput)
        {
            var assessment = _promptGuard.AssessUserInput(request.Question);
            if (assessment.IsFlagged && assessment.Severity == GuardrailSeverity.High)
            {
                sw.Stop();
                activity?.SetTag("guardrail.blocked", true);
                foreach (var rule in assessment.MatchedRules)
                {
                    TenantCopilotTelemetry.RecordGuardrailEvent(tenant.TenantId, "rag_query_stream", assessment.Severity.ToString(), rule);
                }

                TenantCopilotTelemetry.RecordRagQuery(tenant.TenantId, grounded: false);
                yield return new RagStreamEvent(
                    EventType: "metadata",
                    Grounded: false,
                    RetrievedChunks: 0,
                    Citations: [],
                    PromptVersion: PromptRegistry.RagPromptVersion,
                    TenantId: tenant.TenantId,
                    EffectiveRoles: effectiveRoles);
                yield return new RagStreamEvent(EventType: "delta", Delta: BlockedByGuardrailMessage);
                yield return new RagStreamEvent(
                    EventType: "done",
                    Grounded: false,
                    CitationIndicesUsed: [],
                    ModelUsed: BlockedByGuardrailModel,
                    UsedFallback: false,
                    LatencyMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2));
                yield break;
            }
        }

        var retrievedHits = await RetrieveHybridAsync(
            tenant.TenantId,
            effectiveRoles,
            request.Question,
            request.TopK,
            request.Tags,
            request.DocumentId,
            request.SourcePrefix,
            cancellationToken);

        var hits = SanitizeHitsIfEnabled(
            PackContextHits(retrievedHits, _ragOptions.Value.Search.MaxContextChars),
            tenant.TenantId);

        // Zero-Context Fast Path in streaming mode: zero LLM calls.
        if (hits.Count == 0)
        {
            sw.Stop();
            yield return new RagStreamEvent(
                EventType: "metadata",
                Grounded: false,
                RetrievedChunks: 0,
                Citations: [],
                PromptVersion: PromptRegistry.RagPromptVersion,
                TenantId: tenant.TenantId,
                EffectiveRoles: effectiveRoles);

            yield return new RagStreamEvent(
                EventType: "delta",
                Delta: NoAuthorizedContextMessage);

            yield return new RagStreamEvent(
                EventType: "done",
                Grounded: false,
                CitationIndicesUsed: [],
                ModelUsed: NoAuthorizedContextModel,
                UsedFallback: false,
                LatencyMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2));

            yield break;
        }

        var allCitations = BuildCitationsForHits(hits);
        yield return new RagStreamEvent(
            EventType: "metadata",
            Grounded: true,
            RetrievedChunks: hits.Count,
            Citations: allCitations,
            PromptVersion: PromptRegistry.RagPromptVersion,
            TenantId: tenant.TenantId,
            EffectiveRoles: effectiveRoles);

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

        var fullAnswer = new StringBuilder();
        string? modelUsed = null;
        var usedFallback = false;

        await foreach (var update in _chatClient.GetStreamingResponseAsync(messages, chatOptions, cancellationToken))
        {
            modelUsed ??= update.ModelId;
            if (update.AdditionalProperties is not null &&
                update.AdditionalProperties.TryGetValue(UsageMeteringChatClient.UsedFallbackKey, out var fb) &&
                fb is true)
            {
                usedFallback = true;
            }

            if (!string.IsNullOrEmpty(update.Text))
            {
                fullAnswer.Append(update.Text);
                yield return new RagStreamEvent(
                    EventType: "delta",
                    Delta: update.Text);
            }
        }

        sw.Stop();
        var citedIndices = ExtractReferencedCitationIndices(fullAnswer.ToString(), hits.Count);

        yield return new RagStreamEvent(
            EventType: "done",
            Grounded: true,
            CitationIndicesUsed: citedIndices,
            ModelUsed: modelUsed ?? _aiOptions.Value.Primary.Model,
            UsedFallback: usedFallback,
            LatencyMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2));
    }

    public Task<IReadOnlyList<DocumentSummary>> ListDocumentsAsync(CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);
        return _vectorStore.ListDocumentsAsync(tenant.TenantId, effectiveRoles, cancellationToken);
    }

    public async Task DeleteDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        var tenant = RequireTenantContext();
        var effectiveRoles = RbacPolicy.NormalizeRoles(tenant.Roles);
        if (string.IsNullOrWhiteSpace(documentId))
        {
            throw new ArgumentException("DocumentId is required.", nameof(documentId));
        }

        var trimmedId = documentId.Trim();
        var existing = await _vectorStore.GetDocumentAccessInfoAsync(tenant.TenantId, trimmedId, cancellationToken);
        if (existing is null)
        {
            // Idempotent & preserves cross-tenant privacy (does not reveal if another tenant owns this ID).
            return;
        }

        if (!RbacPolicy.IsAuthorized(existing.AllowedRoles, effectiveRoles))
        {
            throw new UnauthorizedAccessException(
                $"Caller roles are not authorized to delete document '{trimmedId}'.");
        }

        await _vectorStore.DeleteDocumentAsync(tenant.TenantId, trimmedId, cancellationToken);
    }

    public static string ComputeDocumentFingerprint(
        string title,
        string? source,
        IReadOnlyCollection<string> normalizedRoles,
        IReadOnlyCollection<string> normalizedTags,
        string normalizedContent)
    {
        var rolesPart = string.Join(',', normalizedRoles.OrderBy(r => r, StringComparer.Ordinal));
        var tagsPart = string.Join(',', normalizedTags.OrderBy(t => t, StringComparer.Ordinal));
        var canonical = $"{title}\0{source ?? string.Empty}\0{rolesPart}\0{tagsPart}\0{normalizedContent}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash);
    }

    public static IReadOnlyList<HybridSearchHit> PackContextHits(
        IReadOnlyList<HybridSearchHit> hits,
        int maxContextChars)
    {
        if (hits.Count == 0)
        {
            return [];
        }

        var budget = Math.Max(200, maxContextChars);
        var packed = new List<HybridSearchHit>(hits.Count);
        var usedChars = 0;

        foreach (var hit in hits)
        {
            var chunkLength = hit.Chunk.Content.Length;
            if (packed.Count == 0)
            {
                if (chunkLength > budget)
                {
                    var truncatedContent = hit.Chunk.Content[..budget].TrimEnd() + "...";
                    packed.Add(hit with { Chunk = hit.Chunk with { Content = truncatedContent } });
                    break;
                }

                packed.Add(hit);
                usedChars += chunkLength;
                continue;
            }

            if (usedChars + chunkLength > budget)
            {
                break;
            }

            packed.Add(hit);
            usedChars += chunkLength;
        }

        return packed;
    }

    private async Task<IReadOnlyList<HybridSearchHit>> RetrieveHybridAsync(
        string tenantId,
        IReadOnlyList<string> effectiveRoles,
        string query,
        int? requestedTopK,
        IReadOnlyList<string>? tags,
        string? documentId,
        string? sourcePrefix,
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
            DocumentId: string.IsNullOrWhiteSpace(documentId) ? null : documentId.Trim(),
            SourcePrefix: string.IsNullOrWhiteSpace(sourcePrefix) ? null : sourcePrefix.Trim());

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

    private static IReadOnlyList<RagCitation> BuildCitationsForHits(IReadOnlyList<HybridSearchHit> hits) =>
        hits.Select((hit, i) => CreateCitation(i + 1, hit)).ToList();

    private static IReadOnlyList<int> ExtractReferencedCitationIndices(string answer, int maxIndex) =>
        CitationMarkerRegex()
            .Matches(answer)
            .Select(m => int.TryParse(m.Groups[1].Value, out var n) ? n : -1)
            .Where(n => n >= 1 && n <= maxIndex)
            .Distinct()
            .OrderBy(n => n)
            .ToList();

    private static IReadOnlyList<RagCitation> ExtractVerifiedCitations(string answer, IReadOnlyList<HybridSearchHit> hits)
    {
        var referencedIndices = ExtractReferencedCitationIndices(answer, hits.Count);

        // If the LLM omitted inline markers despite grounded context, expose the retrieved sources deterministically.
        var targetIndices = referencedIndices.Count > 0
            ? referencedIndices
            : Enumerable.Range(1, hits.Count).ToList();

        return targetIndices
            .Select(idx => CreateCitation(idx, hits[idx - 1]))
            .ToList();
    }

    private static RagCitation CreateCitation(int index, HybridSearchHit hit)
    {
        var snippet = hit.Chunk.Content.Length <= 240
            ? hit.Chunk.Content
            : hit.Chunk.Content[..240].TrimEnd() + "...";

        return new RagCitation(
            Index: index,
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
    }

    private IReadOnlyList<HybridSearchHit> SanitizeHitsIfEnabled(
        IReadOnlyList<HybridSearchHit> hits,
        string tenantId)
    {
        if (!_guardrailOptions.Enabled || !_guardrailOptions.SanitizeRetrievedChunks || hits.Count == 0)
        {
            return hits;
        }

        var sanitized = new List<HybridSearchHit>(hits.Count);
        foreach (var hit in hits)
        {
            var assessment = _promptGuard.SanitizeRetrievedChunk(hit.Chunk.Content);
            if (assessment.IsFlagged)
            {
                foreach (var rule in assessment.MatchedRules)
                {
                    TenantCopilotTelemetry.RecordGuardrailEvent(tenantId, "rag_chunk", assessment.Severity.ToString(), rule);
                }

                sanitized.Add(hit with
                {
                    Chunk = hit.Chunk with { Content = assessment.SanitizedText ?? hit.Chunk.Content }
                });
            }
            else
            {
                sanitized.Add(hit);
            }
        }

        return sanitized;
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
