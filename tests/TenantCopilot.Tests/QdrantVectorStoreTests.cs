using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Rag;

namespace TenantCopilot.Tests;

public sealed class QdrantVectorStoreTests
{
    [Fact]
    public async Task EnsureCollectionAndUpsert_CreatesCollectionAndPayloadIndexes()
    {
        var handler = new RecordingHttpHandler(_ => JsonResponse("""{"result": true}"""));
        using var httpClient = new HttpClient(handler);
        using var store = new QdrantVectorStore("http://localhost:6333", "tc_chunks", 256, "secret-key", NullLogger<QdrantVectorStore>.Instance, httpClient);

        var chunk = CreateChunk("tenant-a", "doc-1", ["finance"], "Refund policy content");
        await store.UpsertAsync([chunk]);

        // 1 GET collection check + 1 PUT create collection + 5 PUT payload indexes + 1 PUT points
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Get && r.Path == "/collections/tc_chunks");
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Put && r.Path == "/collections/tc_chunks" && r.Body.Contains("\"Cosine\""));

        var indexedFields = handler.Requests
            .Where(r => r.Method == HttpMethod.Put && r.Path == "/collections/tc_chunks/index")
            .Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("field_name").GetString())
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("tenant_id", indexedFields);
        Assert.Contains("allowed_roles", indexedFields);
        Assert.Contains("document_id", indexedFields);
        Assert.Contains("tags", indexedFields);
        Assert.Contains("content", indexedFields);

        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Put && r.Path == "/collections/tc_chunks/points");
        Assert.All(handler.Requests, r => Assert.Equal("secret-key", r.ApiKey));
    }

    [Fact]
    public async Task SearchDense_AlwaysIncludesTenantAndRbacMustFilters()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/points/search", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "result": [
                        {
                          "id": "11111111-1111-1111-1111-111111111111",
                          "score": 0.91,
                          "payload": {
                            "tenant_id": "acme",
                            "document_id": "refund-doc",
                            "title": "Refund Policy",
                            "section_title": "Thresholds",
                            "chunk_index": 0,
                            "total_chunks": 1,
                            "content": "Refunds under $5,000 require finance approval.",
                            "allowed_roles": ["finance", "admin"],
                            "tags": ["finance"],
                            "uploaded_by": "cfo",
                            "created_at_utc": "2026-12-23T00:00:00+00:00",
                            "content_hash": "abc"
                          }
                        }
                      ]
                    }
                    """);
            }

            return JsonResponse("""{"result": true}""");
        });

        using var httpClient = new HttpClient(handler);
        using var store = new QdrantVectorStore("http://localhost:6333", "tc_chunks", 256, null, NullLogger<QdrantVectorStore>.Instance, httpClient);

        var hits = await store.SearchDenseAsync(
            new float[256],
            new RetrievalFilter("acme", ["Finance"], Tags: ["Finance"]),
            topK: 5);

        Assert.Single(hits);
        Assert.Equal("refund-doc", hits[0].Chunk.DocumentId);

        var searchReq = handler.Requests.Single(r => r.Path == "/collections/tc_chunks/points/search");
        using var doc = JsonDocument.Parse(searchReq.Body);
        var must = doc.RootElement.GetProperty("filter").GetProperty("must").EnumerateArray().ToList();

        Assert.Contains(must, el =>
            el.GetProperty("key").GetString() == "tenant_id" &&
            el.GetProperty("match").GetProperty("value").GetString() == "acme");

        var roleCondition = must.Single(el => el.GetProperty("key").GetString() == "allowed_roles");
        var roleAny = roleCondition.GetProperty("match").GetProperty("any").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("finance", roleAny);
        Assert.Contains("*", roleAny);
    }

    [Fact]
    public async Task SearchLexical_NestsShouldInsideMustWithTenantAndRbac_AndRanksWithBm25()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/points/scroll", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "result": {
                        "points": [
                          {
                            "id": "11111111-1111-1111-1111-111111111111",
                            "payload": {
                              "tenant_id": "acme",
                              "document_id": "doc-low",
                              "title": "Overview",
                              "chunk_index": 0,
                              "total_chunks": 1,
                              "content": "General quota documentation.",
                              "allowed_roles": ["*"],
                              "tags": []
                            }
                          },
                          {
                            "id": "22222222-2222-2222-2222-222222222222",
                            "payload": {
                              "tenant_id": "acme",
                              "document_id": "doc-exact",
                              "title": "Runbook",
                              "chunk_index": 0,
                              "total_chunks": 1,
                              "content": "ERR_QUOTA_429 occurs when monthly API quota is exceeded.",
                              "allowed_roles": ["*"],
                              "tags": []
                            }
                          }
                        ]
                      }
                    }
                    """);
            }

            return JsonResponse("""{"result": true}""");
        });

        using var httpClient = new HttpClient(handler);
        using var store = new QdrantVectorStore("http://localhost:6333", "tc_chunks", 256, null, NullLogger<QdrantVectorStore>.Instance, httpClient);

        var hits = await store.SearchLexicalAsync("ERR_QUOTA_429", new RetrievalFilter("acme", ["user"]), topK: 5);

        Assert.NotEmpty(hits);
        Assert.Equal("doc-exact", hits[0].Chunk.DocumentId);

        var scrollReq = handler.Requests.Single(r => r.Path == "/collections/tc_chunks/points/scroll");
        using var doc = JsonDocument.Parse(scrollReq.Body);
        var must = doc.RootElement.GetProperty("filter").GetProperty("must").EnumerateArray().ToList();
        Assert.Contains(must, el => el.TryGetProperty("key", out var k) && k.GetString() == "tenant_id");
        Assert.Contains(must, el => el.TryGetProperty("key", out var k) && k.GetString() == "allowed_roles");
        Assert.Contains(must, el => el.TryGetProperty("should", out _));
    }

    [Fact]
    public async Task DeleteDocument_RequiresBothTenantIdAndDocumentId()
    {
        var handler = new RecordingHttpHandler(_ => JsonResponse("""{"result": true}"""));
        using var httpClient = new HttpClient(handler);
        using var store = new QdrantVectorStore("http://localhost:6333", "tc_chunks", 256, null, NullLogger<QdrantVectorStore>.Instance, httpClient);

        await store.DeleteDocumentAsync("tenant-x", "doc-99");

        var deleteReq = handler.Requests.Single(r => r.Path == "/collections/tc_chunks/points/delete");
        using var doc = JsonDocument.Parse(deleteReq.Body);
        var must = doc.RootElement.GetProperty("filter").GetProperty("must").EnumerateArray().ToList();
        Assert.Equal(2, must.Count);
        Assert.Contains(must, el => el.GetProperty("key").GetString() == "tenant_id" && el.GetProperty("match").GetProperty("value").GetString() == "tenant-x");
        Assert.Contains(must, el => el.GetProperty("key").GetString() == "document_id" && el.GetProperty("match").GetProperty("value").GetString() == "doc-99");
    }

    [Fact]
    public async Task EmptyRoles_FailsClosedWithoutCallingQdrant()
    {
        var handler = new RecordingHttpHandler(_ => JsonResponse("""{"result": []}"""));
        using var httpClient = new HttpClient(handler);
        using var store = new QdrantVectorStore("http://localhost:6333", "tc_chunks", 256, null, NullLogger<QdrantVectorStore>.Instance, httpClient);

        var dense = await store.SearchDenseAsync(new float[256], new RetrievalFilter("acme", []), topK: 5);
        var lexical = await store.SearchLexicalAsync("refund", new RetrievalFilter("acme", []), topK: 5);
        var docs = await store.ListDocumentsAsync("acme", []);

        Assert.Empty(dense);
        Assert.Empty(lexical);
        Assert.Empty(docs);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetDocumentAccessInfo_ScrollsByTenantAndDocumentId_AndReadsFingerprint()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/points/scroll", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "result": {
                        "points": [
                          {
                            "id": "11111111-1111-1111-1111-111111111111",
                            "payload": {
                              "tenant_id": "acme",
                              "document_id": "refund-doc",
                              "title": "Refund Policy",
                              "chunk_index": 0,
                              "total_chunks": 2,
                              "content": "Chunk 0",
                              "allowed_roles": ["finance", "admin"],
                              "tags": ["finance"],
                              "document_fingerprint": "fp-abc123"
                            }
                          },
                          {
                            "id": "22222222-2222-2222-2222-222222222222",
                            "payload": {
                              "tenant_id": "acme",
                              "document_id": "refund-doc",
                              "title": "Refund Policy",
                              "chunk_index": 1,
                              "total_chunks": 2,
                              "content": "Chunk 1",
                              "allowed_roles": ["finance", "admin"],
                              "tags": ["finance"],
                              "document_fingerprint": "fp-abc123"
                            }
                          }
                        ]
                      }
                    }
                    """);
            }

            return JsonResponse("""{"result": true}""");
        });

        using var httpClient = new HttpClient(handler);
        using var store = new QdrantVectorStore("http://localhost:6333", "tc_chunks", 256, null, NullLogger<QdrantVectorStore>.Instance, httpClient);

        var info = await store.GetDocumentAccessInfoAsync("acme", "refund-doc");

        Assert.NotNull(info);
        Assert.Equal("refund-doc", info.DocumentId);
        Assert.Equal("fp-abc123", info.DocumentFingerprint);
        Assert.Equal(2, info.ChunkCount);
        Assert.Equal(["finance", "admin"], info.AllowedRoles);

        var scrollReq = handler.Requests.Single(r => r.Path == "/collections/tc_chunks/points/scroll");
        using var doc = JsonDocument.Parse(scrollReq.Body);
        var must = doc.RootElement.GetProperty("filter").GetProperty("must").EnumerateArray().ToList();
        Assert.Contains(must, el => el.GetProperty("key").GetString() == "tenant_id" && el.GetProperty("match").GetProperty("value").GetString() == "acme");
        Assert.Contains(must, el => el.GetProperty("key").GetString() == "document_id" && el.GetProperty("match").GetProperty("value").GetString() == "refund-doc");
    }

    [Fact]
    public async Task SearchDense_FiltersResultsBySourcePrefix()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/points/search", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "result": [
                        {
                          "id": "11111111-1111-1111-1111-111111111111",
                          "score": 0.95,
                          "payload": {
                            "tenant_id": "acme",
                            "document_id": "support-doc",
                            "title": "Support FAQ",
                            "source": "docs/support/refunds.md",
                            "chunk_index": 0,
                            "total_chunks": 1,
                            "content": "Support refund FAQ.",
                            "allowed_roles": ["*"],
                            "tags": []
                          }
                        },
                        {
                          "id": "22222222-2222-2222-2222-222222222222",
                          "score": 0.89,
                          "payload": {
                            "tenant_id": "acme",
                            "document_id": "finance-doc",
                            "title": "Finance Policy",
                            "source": "docs/finance/refunds.md",
                            "chunk_index": 0,
                            "total_chunks": 1,
                            "content": "Finance refund policy.",
                            "allowed_roles": ["finance"],
                            "tags": []
                          }
                        }
                      ]
                    }
                    """);
            }

            return JsonResponse("""{"result": true}""");
        });

        using var httpClient = new HttpClient(handler);
        using var store = new QdrantVectorStore("http://localhost:6333", "tc_chunks", 256, null, NullLogger<QdrantVectorStore>.Instance, httpClient);

        var hits = await store.SearchDenseAsync(
            new float[256],
            new RetrievalFilter("acme", ["finance"], SourcePrefix: "docs/finance/"),
            topK: 5);

        Assert.Single(hits);
        Assert.Equal("finance-doc", hits[0].Chunk.DocumentId);
    }

    private static DocumentChunkRecord CreateChunk(string tenantId, string docId, IReadOnlyList<string> roles, string content) => new(
        PointId: MarkdownAwareTextChunker.CreateDeterministicPointId(tenantId, docId, 0),
        TenantId: tenantId,
        DocumentId: docId,
        Title: docId,
        SectionTitle: null,
        Source: null,
        ChunkIndex: 0,
        TotalChunks: 1,
        Content: content,
        AllowedRoles: roles,
        Tags: [],
        UploadedBy: "tester",
        CreatedAtUtc: DateTimeOffset.UtcNow,
        ContentHash: MarkdownAwareTextChunker.ComputeContentHash(content),
        Vector: new float[256]);

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed record RecordedRequest(HttpMethod Method, string Path, string Body, string? ApiKey);

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<RecordedRequest> Requests { get; } = [];

        public RecordingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            var apiKey = request.Headers.TryGetValues("api-key", out var vals) ? vals.FirstOrDefault() : null;
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.AbsolutePath, body, apiKey));

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.StartsWith("/collections/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return _responder(request);
        }
    }
}
