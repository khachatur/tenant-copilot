using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;

namespace TenantCopilot.Core.Rag;

/// <summary>
/// Qdrant HTTP REST API vector store enforcing mandatory pre-filtered multi-tenant
/// (<c>tenant_id</c>) and fail-closed RBAC (<c>allowed_roles</c>) conditions on every query,
/// scroll, and delete operation.
/// </summary>
public sealed class QdrantVectorStore : IVectorStore, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly (string Field, string Schema)[] PayloadIndexes =
    [
        ("tenant_id", "keyword"),
        ("allowed_roles", "keyword"),
        ("document_id", "keyword"),
        ("tags", "keyword"),
        ("content", "text")
    ];

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _collectionName;
    private readonly int _vectorDimensions;
    private readonly ILogger<QdrantVectorStore> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _collectionReady;

    public QdrantVectorStore(
        IOptions<RagOptions> options,
        ILogger<QdrantVectorStore> logger,
        HttpClient? httpClient = null)
        : this(
            options.Value.VectorStore.Endpoint,
            options.Value.VectorStore.CollectionName,
            options.Value.Embeddings.Dimensions,
            options.Value.VectorStore.ApiKey,
            logger,
            httpClient)
    {
    }

    public QdrantVectorStore(
        string endpoint,
        string collectionName,
        int vectorDimensions,
        string? apiKey,
        ILogger<QdrantVectorStore> logger,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(collectionName))
        {
            throw new ArgumentException("Qdrant collection name is required.", nameof(collectionName));
        }

        _collectionName = collectionName.Trim();
        _vectorDimensions = Math.Clamp(vectorDimensions, 16, 4096);
        _logger = logger;

        var baseUri = new Uri(
            (string.IsNullOrWhiteSpace(endpoint) ? "http://localhost:6333" : endpoint).TrimEnd('/') + "/");

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
            if (_httpClient.BaseAddress is null)
            {
                _httpClient.BaseAddress = baseUri;
            }
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            _httpClient = new HttpClient(handler)
            {
                BaseAddress = baseUri,
                Timeout = TimeSpan.FromSeconds(30)
            };
            _ownsHttpClient = true;
        }

        if (!string.IsNullOrWhiteSpace(apiKey) && !_httpClient.DefaultRequestHeaders.Contains("api-key"))
        {
            _httpClient.DefaultRequestHeaders.Add("api-key", apiKey);
        }
    }

    public string ProviderName => "Qdrant";

    public async Task EnsureCollectionAsync(CancellationToken cancellationToken = default)
    {
        if (_collectionReady)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_collectionReady)
            {
                return;
            }

            var escaped = Uri.EscapeDataString(_collectionName);
            using var checkResponse = await _httpClient.GetAsync($"collections/{escaped}", cancellationToken);

            if (checkResponse.StatusCode == HttpStatusCode.NotFound)
            {
                var createPayload = new
                {
                    vectors = new
                    {
                        size = _vectorDimensions,
                        distance = "Cosine"
                    }
                };

                using var createResponse = await _httpClient.PutAsJsonAsync(
                    $"collections/{escaped}",
                    createPayload,
                    JsonOptions,
                    cancellationToken);
                createResponse.EnsureSuccessStatusCode();

                _logger.LogInformation(
                    "Created Qdrant collection {Collection} (dims={Dimensions}, distance=Cosine).",
                    _collectionName,
                    _vectorDimensions);
            }
            else
            {
                checkResponse.EnsureSuccessStatusCode();
            }

            foreach (var (field, schema) in PayloadIndexes)
            {
                var indexPayload = new
                {
                    field_name = field,
                    field_schema = schema
                };

                using var indexResponse = await _httpClient.PutAsJsonAsync(
                    $"collections/{escaped}/index?wait=true",
                    indexPayload,
                    JsonOptions,
                    cancellationToken);
                indexResponse.EnsureSuccessStatusCode();
            }

            _collectionReady = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task UpsertAsync(IReadOnlyList<DocumentChunkRecord> chunks, CancellationToken cancellationToken = default)
    {
        if (chunks.Count == 0)
        {
            return;
        }

        await EnsureCollectionAsync(cancellationToken);

        var points = chunks.Select(c =>
        {
            RbacPolicy.ValidateTenantId(c.TenantId);
            return new
            {
                id = c.PointId.ToString("D"),
                vector = c.Vector,
                payload = new Dictionary<string, object?>
                {
                    ["tenant_id"] = c.TenantId,
                    ["document_id"] = c.DocumentId,
                    ["title"] = c.Title,
                    ["section_title"] = c.SectionTitle,
                    ["source"] = c.Source,
                    ["chunk_index"] = c.ChunkIndex,
                    ["total_chunks"] = c.TotalChunks,
                    ["content"] = c.Content,
                    ["allowed_roles"] = RbacPolicy.NormalizeRoles(c.AllowedRoles),
                    ["tags"] = RbacPolicy.NormalizeRoles(c.Tags),
                    ["uploaded_by"] = c.UploadedBy,
                    ["created_at_utc"] = c.CreatedAtUtc.ToString("O"),
                    ["content_hash"] = c.ContentHash,
                    ["document_fingerprint"] = c.DocumentFingerprint
                }
            };
        }).ToList();

        var escaped = Uri.EscapeDataString(_collectionName);
        using var response = await _httpClient.PutAsJsonAsync(
            $"collections/{escaped}/points?wait=true",
            new { points },
            JsonOptions,
            cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task DeleteDocumentAsync(string tenantId, string documentId, CancellationToken cancellationToken = default)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return;
        }

        await EnsureCollectionAsync(cancellationToken);

        var body = new
        {
            filter = new
            {
                must = new object[]
                {
                    new { key = "tenant_id", match = new { value = tenantId } },
                    new { key = "document_id", match = new { value = documentId } }
                }
            }
        };

        var escaped = Uri.EscapeDataString(_collectionName);
        using var response = await _httpClient.PostAsJsonAsync(
            $"collections/{escaped}/points/delete?wait=true",
            body,
            JsonOptions,
            cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<ScoredChunk>> SearchDenseAsync(
        ReadOnlyMemory<float> queryVector,
        RetrievalFilter filter,
        int topK,
        CancellationToken cancellationToken = default)
    {
        RbacPolicy.ValidateTenantId(filter.TenantId);
        var normalizedRoles = RbacPolicy.NormalizeRoles(filter.UserRoles);
        if (normalizedRoles.Count == 0 || topK <= 0 || queryVector.IsEmpty)
        {
            return [];
        }

        await EnsureCollectionAsync(cancellationToken);

        var qdrantFilter = BuildQdrantFilter(filter, normalizedRoles);
        var hasSourcePrefix = !string.IsNullOrWhiteSpace(filter.SourcePrefix);
        var body = new
        {
            vector = queryVector.ToArray(),
            limit = hasSourcePrefix ? Math.Max(topK * 3, 20) : topK,
            filter = qdrantFilter,
            with_payload = true,
            with_vector = false
        };

        var escaped = Uri.EscapeDataString(_collectionName);
        using var response = await _httpClient.PostAsJsonAsync(
            $"collections/{escaped}/points/search",
            body,
            JsonOptions,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        var envelope = await response.Content.ReadFromJsonAsync<QdrantSearchEnvelope>(JsonOptions, cancellationToken);
        if (envelope?.Result is null || envelope.Result.Count == 0)
        {
            return [];
        }

        var sourcePrefix = hasSourcePrefix ? filter.SourcePrefix!.Trim() : null;
        var results = new List<ScoredChunk>(envelope.Result.Count);
        foreach (var point in envelope.Result)
        {
            var record = MapToChunkRecord(point.Id, point.Payload);
            if (record is null || point.Score <= 0)
            {
                continue;
            }

            if (sourcePrefix is not null && !MatchesSourcePrefix(record.Source, sourcePrefix))
            {
                continue;
            }

            results.Add(new ScoredChunk(record, Math.Round(point.Score, 6)));
            if (results.Count >= topK)
            {
                break;
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<ScoredChunk>> SearchLexicalAsync(
        string query,
        RetrievalFilter filter,
        int topK,
        CancellationToken cancellationToken = default)
    {
        RbacPolicy.ValidateTenantId(filter.TenantId);
        var normalizedRoles = RbacPolicy.NormalizeRoles(filter.UserRoles);
        if (normalizedRoles.Count == 0 || topK <= 0 || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var queryTerms = Bm25Scorer.Tokenize(query).Distinct(StringComparer.Ordinal).Take(16).ToList();
        if (queryTerms.Count == 0)
        {
            return [];
        }

        await EnsureCollectionAsync(cancellationToken);

        var mustConditions = BuildMustConditions(filter, normalizedRoles);
        // Nest `should` inside `must` so Qdrant requires at least one matching token
        // while strictly enforcing tenant_id and allowed_roles.
        mustConditions.Add(new Dictionary<string, object>
        {
            ["should"] = queryTerms
                .Select(term => new { key = "content", match = new { text = term } })
                .ToList()
        });

        var body = new
        {
            filter = new { must = mustConditions },
            limit = Math.Max(topK * 4, 50),
            with_payload = true,
            with_vector = false
        };

        var escaped = Uri.EscapeDataString(_collectionName);
        using var response = await _httpClient.PostAsJsonAsync(
            $"collections/{escaped}/points/scroll",
            body,
            JsonOptions,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        var envelope = await response.Content.ReadFromJsonAsync<QdrantScrollEnvelope>(JsonOptions, cancellationToken);
        var points = envelope?.Result?.Points;
        if (points is null || points.Count == 0)
        {
            return [];
        }

        var sourcePrefix = string.IsNullOrWhiteSpace(filter.SourcePrefix) ? null : filter.SourcePrefix.Trim();
        var candidates = new List<DocumentChunkRecord>(points.Count);
        foreach (var point in points)
        {
            var record = MapToChunkRecord(point.Id, point.Payload);
            if (record is null)
            {
                continue;
            }

            if (sourcePrefix is not null && !MatchesSourcePrefix(record.Source, sourcePrefix))
            {
                continue;
            }

            candidates.Add(record);
        }

        return Bm25Scorer.Rank(query, candidates, topK);
    }

    public async Task<IReadOnlyList<DocumentSummary>> ListDocumentsAsync(
        string tenantId,
        IReadOnlyCollection<string> userRoles,
        CancellationToken cancellationToken = default)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        var normalizedRoles = RbacPolicy.NormalizeRoles(userRoles);
        if (normalizedRoles.Count == 0)
        {
            return [];
        }

        await EnsureCollectionAsync(cancellationToken);

        var filter = new RetrievalFilter(tenantId, normalizedRoles);
        var qdrantFilter = BuildQdrantFilter(filter, normalizedRoles);
        var allRecords = new List<DocumentChunkRecord>();
        JsonElement? nextOffset = null;
        var escaped = Uri.EscapeDataString(_collectionName);

        do
        {
            var body = new Dictionary<string, object?>
            {
                ["filter"] = qdrantFilter,
                ["limit"] = 250,
                ["with_payload"] = true,
                ["with_vector"] = false
            };

            if (nextOffset.HasValue && nextOffset.Value.ValueKind != JsonValueKind.Null)
            {
                body["offset"] = nextOffset.Value;
            }

            using var response = await _httpClient.PostAsJsonAsync(
                $"collections/{escaped}/points/scroll",
                body,
                JsonOptions,
                cancellationToken);
            response.EnsureSuccessStatusCode();

            var envelope = await response.Content.ReadFromJsonAsync<QdrantScrollEnvelope>(JsonOptions, cancellationToken);
            var points = envelope?.Result?.Points;
            if (points is not null)
            {
                foreach (var point in points)
                {
                    var record = MapToChunkRecord(point.Id, point.Payload);
                    if (record is not null)
                    {
                        allRecords.Add(record);
                    }
                }
            }

            nextOffset = envelope?.Result?.NextPageOffset;
        }
        while (nextOffset.HasValue && nextOffset.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined));

        return allRecords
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
    }

    public async Task<DocumentAccessInfo?> GetDocumentAccessInfoAsync(
        string tenantId,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        RbacPolicy.ValidateTenantId(tenantId);
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return null;
        }

        await EnsureCollectionAsync(cancellationToken);

        var body = new
        {
            filter = new
            {
                must = new object[]
                {
                    new { key = "tenant_id", match = new { value = tenantId } },
                    new { key = "document_id", match = new { value = documentId } }
                }
            },
            limit = 250,
            with_payload = true,
            with_vector = false
        };

        var escaped = Uri.EscapeDataString(_collectionName);
        using var response = await _httpClient.PostAsJsonAsync(
            $"collections/{escaped}/points/scroll",
            body,
            JsonOptions,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        var envelope = await response.Content.ReadFromJsonAsync<QdrantScrollEnvelope>(JsonOptions, cancellationToken);
        var points = envelope?.Result?.Points;
        if (points is null || points.Count == 0)
        {
            return null;
        }

        var firstRecord = MapToChunkRecord(points[0].Id, points[0].Payload);
        if (firstRecord is null)
        {
            return null;
        }

        return new DocumentAccessInfo(
            DocumentId: firstRecord.DocumentId,
            AllowedRoles: firstRecord.AllowedRoles,
            DocumentFingerprint: firstRecord.DocumentFingerprint,
            ChunkCount: points.Count);
    }

    public static object BuildQdrantFilter(RetrievalFilter filter, IReadOnlyList<string> normalizedRoles) =>
        new { must = BuildMustConditions(filter, normalizedRoles) };

    private static List<object> BuildMustConditions(RetrievalFilter filter, IReadOnlyList<string> normalizedRoles)
    {
        var roleValues = normalizedRoles
            .Append(RbacPolicy.WildcardRole)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var must = new List<object>
        {
            new { key = "tenant_id", match = new { value = filter.TenantId } },
            new { key = "allowed_roles", match = new { any = roleValues } }
        };

        if (!string.IsNullOrWhiteSpace(filter.DocumentId))
        {
            must.Add(new { key = "document_id", match = new { value = filter.DocumentId } });
        }

        var normalizedTags = RbacPolicy.NormalizeRoles(filter.Tags);
        if (normalizedTags.Count > 0)
        {
            must.Add(new { key = "tags", match = new { any = normalizedTags } });
        }

        return must;
    }

    private static DocumentChunkRecord? MapToChunkRecord(JsonElement idElement, Dictionary<string, JsonElement>? payload)
    {
        if (payload is null)
        {
            return null;
        }

        var idStr = idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : idElement.ToString();
        var pointId = Guid.TryParse(idStr, out var parsedGuid) ? parsedGuid : Guid.Empty;

        var tenantId = GetString(payload, "tenant_id") ?? string.Empty;
        var documentId = GetString(payload, "document_id") ?? string.Empty;
        var title = GetString(payload, "title") ?? documentId;
        var content = GetString(payload, "content") ?? string.Empty;

        var createdAtRaw = GetString(payload, "created_at_utc");
        var createdAt = DateTimeOffset.TryParse(createdAtRaw, out var dto) ? dto : DateTimeOffset.UtcNow;

        return new DocumentChunkRecord(
            PointId: pointId,
            TenantId: tenantId,
            DocumentId: documentId,
            Title: title,
            SectionTitle: GetString(payload, "section_title"),
            Source: GetString(payload, "source"),
            ChunkIndex: GetInt(payload, "chunk_index"),
            TotalChunks: GetInt(payload, "total_chunks"),
            Content: content,
            AllowedRoles: GetStringArray(payload, "allowed_roles"),
            Tags: GetStringArray(payload, "tags"),
            UploadedBy: GetString(payload, "uploaded_by") ?? string.Empty,
            CreatedAtUtc: createdAt,
            ContentHash: GetString(payload, "content_hash") ?? string.Empty,
            Vector: [],
            DocumentFingerprint: GetString(payload, "document_fingerprint"));
    }

    private static bool MatchesSourcePrefix(string? source, string prefix) =>
        !string.IsNullOrWhiteSpace(source) &&
        source.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    private static string? GetString(Dictionary<string, JsonElement> payload, string key) =>
        payload.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int GetInt(Dictionary<string, JsonElement> payload, string key) =>
        payload.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val)
            ? val
            : 0;

    private static IReadOnlyList<string> GetStringArray(Dictionary<string, JsonElement> payload, string key)
    {
        if (!payload.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    list.Add(value);
                }
            }
        }

        return list;
    }

    public void Dispose()
    {
        _initLock.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private sealed record QdrantSearchEnvelope(
        [property: JsonPropertyName("result")] List<QdrantPoint>? Result);

    private sealed record QdrantScrollEnvelope(
        [property: JsonPropertyName("result")] QdrantScrollResult? Result);

    private sealed record QdrantScrollResult(
        [property: JsonPropertyName("points")] List<QdrantPoint>? Points,
        [property: JsonPropertyName("next_page_offset")] JsonElement? NextPageOffset);

    private sealed record QdrantPoint(
        [property: JsonPropertyName("id")] JsonElement Id,
        [property: JsonPropertyName("score")] double Score,
        [property: JsonPropertyName("payload")] Dictionary<string, JsonElement>? Payload);
}
