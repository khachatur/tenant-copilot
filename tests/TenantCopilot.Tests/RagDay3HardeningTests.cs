using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Rag;
using TenantCopilot.Core.Services;
using TenantCopilot.Tests.Fakes;

namespace TenantCopilot.Tests;

public sealed class RagDay3HardeningTests
{
    private sealed class CountingEmbeddingGenerator
        : DelegatingEmbeddingGenerator<string, Embedding<float>>
    {
        public int CallCount { get; private set; }

        public CountingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner)
            : base(inner)
        {
        }

        public override Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return base.GenerateAsync(values, options, cancellationToken);
        }
    }

    private static (RagService Service, TenantContextAccessor Accessor, CountingEmbeddingGenerator Embeddings, FakeChatClient Chat)
        BuildHarness(int maxContextChars = 6000)
    {
        var ragOptions = Options.Create(new RagOptions
        {
            Search = new HybridSearchConfig { MaxContextChars = maxContextChars },
            Ingestion = new IngestionConfig { SkipUnchangedDocuments = true, MaxBatchSize = 5 }
        });

        var aiOptions = Options.Create(new AiProviderOptions
        {
            Primary = new ProviderConfig { Provider = "Fake", Model = "fake-rag-model" }
        });

        var accessor = new TenantContextAccessor();
        var embeddings = new CountingEmbeddingGenerator(new DeterministicHashEmbeddingGenerator(ragOptions.Value.Embeddings.Dimensions));
        var chat = FakeChatClient.Returning(
            "Refunds under $5,000 require finance approval [1].",
            modelId: "fake-rag-model");

        var service = new RagService(
            new MarkdownAwareTextChunker(ragOptions),
            embeddings,
            new InMemoryVectorStore(),
            chat,
            accessor,
            ragOptions,
            aiOptions);

        return (service, accessor, embeddings, chat);
    }

    [Fact]
    public async Task ReIngestUnchangedDocument_SkipsEmbeddingAndUpsert()
    {
        var (service, accessor, embeddings, _) = BuildHarness();
        accessor.Current = new TenantContext("acme", "admin-1", ["admin"]);

        var req = new IngestDocumentRequest(
            Title: "API Quota Runbook",
            Content: "# Error ERR_QUOTA_429\nMonthly quota exceeded.",
            DocumentId: "runbook-quota",
            AllowedRoles: ["*"],
            Source: "docs/runbooks/quota.md",
            Tags: ["api"]);

        var first = await service.IngestAsync(req);
        var second = await service.IngestAsync(req);

        Assert.False(first.Skipped);
        Assert.True(second.Skipped);
        Assert.Equal(first.ChunksIndexed, second.ChunksIndexed);
        Assert.Equal(1, embeddings.CallCount);
    }

    [Fact]
    public async Task ReIngestChangedDocument_ReEmbedsAndUpdates()
    {
        var (service, accessor, embeddings, _) = BuildHarness();
        accessor.Current = new TenantContext("acme", "admin-1", ["admin"]);

        var first = await service.IngestAsync(new IngestDocumentRequest(
            Title: "Refund Policy",
            Content: "Threshold is $5,000.",
            DocumentId: "refund-policy",
            AllowedRoles: ["finance", "admin"]));

        var changedContent = await service.IngestAsync(new IngestDocumentRequest(
            Title: "Refund Policy",
            Content: "Threshold is $10,000.",
            DocumentId: "refund-policy",
            AllowedRoles: ["finance", "admin"]));

        var changedRoles = await service.IngestAsync(new IngestDocumentRequest(
            Title: "Refund Policy",
            Content: "Threshold is $10,000.",
            DocumentId: "refund-policy",
            AllowedRoles: ["admin"]));

        Assert.False(first.Skipped);
        Assert.False(changedContent.Skipped);
        Assert.False(changedRoles.Skipped);
        Assert.Equal(3, embeddings.CallCount);
    }

    [Fact]
    public async Task RbacDeleteProtection_UnauthorizedRoleGetsForbidden_AuthorizedRoleSucceeds()
    {
        var (service, accessor, _, _) = BuildHarness();

        accessor.Current = new TenantContext("acme", "cfo", ["finance"]);
        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Finance Policy",
            Content: "Secret refund policy for finance.",
            DocumentId: "finance-doc",
            AllowedRoles: ["finance", "admin"]));

        accessor.Current = new TenantContext("acme", "support", ["user"]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DeleteDocumentAsync("finance-doc"));

        accessor.Current = new TenantContext("acme", "cfo", ["finance"]);
        var stillThere = await service.ListDocumentsAsync();
        Assert.Single(stillThere);

        await service.DeleteDocumentAsync("finance-doc");
        var afterDelete = await service.ListDocumentsAsync();
        Assert.Empty(afterDelete);
    }

    [Fact]
    public async Task RbacOverwriteProtection_UnauthorizedRoleCannotOverwriteRestrictedDoc()
    {
        var (service, accessor, embeddings, _) = BuildHarness();

        accessor.Current = new TenantContext("acme", "cfo", ["finance"]);
        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Finance Policy",
            Content: "Original finance policy.",
            DocumentId: "finance-doc",
            AllowedRoles: ["finance"]));

        accessor.Current = new TenantContext("acme", "attacker", ["user"]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.IngestAsync(new IngestDocumentRequest(
                Title: "Tampered",
                Content: "Overwritten by user.",
                DocumentId: "finance-doc",
                AllowedRoles: ["*"])));

        Assert.Equal(1, embeddings.CallCount);
    }

    [Fact]
    public async Task BatchIngest_IsolatesPerDocumentFailuresAndTracksSkipped()
    {
        var (service, accessor, _, _) = BuildHarness();
        accessor.Current = new TenantContext("acme", "admin-1", ["admin"]);

        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Existing Doc",
            Content: "Already indexed content.",
            DocumentId: "doc-existing",
            AllowedRoles: ["*"]));

        var batchResult = await service.IngestBatchAsync(new BatchIngestRequest(
        [
            new IngestDocumentRequest("Existing Doc", "Already indexed content.", DocumentId: "doc-existing", AllowedRoles: ["*"]),
            new IngestDocumentRequest("New Doc", "Fresh content to index.", DocumentId: "doc-new", AllowedRoles: ["*"]),
            new IngestDocumentRequest("", "Missing title should fail.", DocumentId: "doc-invalid")
        ]));

        Assert.Equal(3, batchResult.TotalRequested);
        Assert.Equal(1, batchResult.IndexedCount);
        Assert.Equal(1, batchResult.SkippedCount);
        Assert.Equal(1, batchResult.FailedCount);
        Assert.True(batchResult.Results[0].Success && batchResult.Results[0].Skipped);
        Assert.True(batchResult.Results[1].Success && !batchResult.Results[1].Skipped);
        Assert.False(batchResult.Results[2].Success);
        Assert.NotNull(batchResult.Results[2].Error);
    }

    [Fact]
    public async Task SourcePrefixFilter_NarrowsHybridSearchResults()
    {
        var (service, accessor, _, _) = BuildHarness();
        accessor.Current = new TenantContext("acme", "admin-1", ["admin", "finance"]);

        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Finance Refund Guide",
            Content: "Refund approval workflow for INV-4421.",
            DocumentId: "fin-1",
            Source: "docs/finance/refunds.md",
            AllowedRoles: ["finance", "admin"]));

        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Support Refund FAQ",
            Content: "Refund approval workflow for INV-4421.",
            DocumentId: "sup-1",
            Source: "docs/support/refunds.md",
            AllowedRoles: ["*"]));

        var filtered = await service.SearchAsync(new RagSearchRequest(
            Query: "INV-4421 refund approval",
            SourcePrefix: "docs/finance/"));

        Assert.Single(filtered.Hits);
        Assert.Equal("fin-1", filtered.Hits[0].DocumentId);
    }

    [Fact]
    public async Task ContextBudgetPacking_CapsRetrievedChunksToMaxContextChars()
    {
        var (service, accessor, _, _) = BuildHarness(maxContextChars: 250);
        accessor.Current = new TenantContext("acme", "admin-1", ["admin"]);

        await service.IngestAsync(new IngestDocumentRequest("Doc 1", new string('A', 200) + " refund", DocumentId: "d1", AllowedRoles: ["*"]));
        await service.IngestAsync(new IngestDocumentRequest("Doc 2", new string('B', 200) + " refund", DocumentId: "d2", AllowedRoles: ["*"]));
        await service.IngestAsync(new IngestDocumentRequest("Doc 3", new string('C', 200) + " refund", DocumentId: "d3", AllowedRoles: ["*"]));

        var response = await service.QueryAsync(new RagQueryRequest("refund", TopK: 5));

        Assert.True(response.Grounded);
        Assert.Equal(1, response.RetrievedChunks);
    }

    [Fact]
    public async Task StreamQueryAsync_EmitsMetadataDeltasAndVerifiedCitationIndices()
    {
        var ragOptions = Options.Create(new RagOptions());
        var aiOptions = Options.Create(new AiProviderOptions
        {
            Primary = new ProviderConfig { Provider = "Fake", Model = "fake-stream" }
        });
        var accessor = new TenantContextAccessor { Current = new TenantContext("acme", "analyst", ["finance"]) };
        var streamChat = new FakeChatClient(streamHandler: (_, _, _) => StreamCitedAnswer());

        var service = new RagService(
            new MarkdownAwareTextChunker(ragOptions),
            new DeterministicHashEmbeddingGenerator(ragOptions.Value.Embeddings.Dimensions),
            new InMemoryVectorStore(),
            streamChat,
            accessor,
            ragOptions,
            aiOptions);

        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Refund Policy",
            Content: "Refunds under $5,000 require finance approval.",
            DocumentId: "refund-policy",
            AllowedRoles: ["finance"]));

        var events = new List<RagStreamEvent>();
        await foreach (var evt in service.StreamQueryAsync(new RagQueryRequest("refund approval")))
        {
            events.Add(evt);
        }

        Assert.Equal("metadata", events[0].EventType);
        Assert.True(events[0].Grounded);
        Assert.Single(events[0].Citations!);

        var combinedText = string.Concat(events.Where(e => e.EventType == "delta").Select(e => e.Delta));
        Assert.Contains("[1]", combinedText);

        var done = events[^1];
        Assert.Equal("done", done.EventType);
        Assert.True(done.Grounded);
        Assert.Equal([1], done.CitationIndicesUsed);
        Assert.Equal("fake-stream", done.ModelUsed);
    }

    [Fact]
    public async Task StreamQueryAsync_UnauthorizedRoleShortCircuitsWithZeroLlmCalls()
    {
        var (service, accessor, _, chat) = BuildHarness();

        accessor.Current = new TenantContext("acme", "cfo", ["finance"]);
        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Finance Policy",
            Content: "Confidential refund thresholds.",
            DocumentId: "finance-only",
            AllowedRoles: ["finance"]));

        accessor.Current = new TenantContext("acme", "support", ["user"]);
        var events = new List<RagStreamEvent>();
        await foreach (var evt in service.StreamQueryAsync(new RagQueryRequest("refund thresholds")))
        {
            events.Add(evt);
        }

        Assert.Equal(0, chat.CallCount);
        Assert.Equal("metadata", events[0].EventType);
        Assert.False(events[0].Grounded);
        Assert.Empty(events[0].Citations!);
        Assert.Equal("done", events[^1].EventType);
        Assert.Equal(RagService.NoAuthorizedContextModel, events[^1].ModelUsed);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamCitedAnswer()
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "Approval threshold ") { ModelId = "fake-stream" };
        yield return new ChatResponseUpdate(ChatRole.Assistant, "is $5,000 [1].") { ModelId = "fake-stream" };
    }
}
