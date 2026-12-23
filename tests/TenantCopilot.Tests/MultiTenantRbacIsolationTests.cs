using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Rag;
using TenantCopilot.Core.Services;
using TenantCopilot.Tests.Fakes;

namespace TenantCopilot.Tests;

public sealed class MultiTenantRbacIsolationTests
{
    private static (RagService Service, TenantContextAccessor Accessor, FakeChatClient Chat, InMemoryUsageTracker Tracker) BuildHarness()
    {
        var ragOptions = Options.Create(new RagOptions());
        var aiOptions = Options.Create(new AiProviderOptions
        {
            Primary = new ProviderConfig { Provider = "Fake", Model = "fake-rag-model" }
        });

        var accessor = new TenantContextAccessor();
        var tracker = new InMemoryUsageTracker();
        var chat = FakeChatClient.Returning("Approved refund threshold is $5,000 [1].");

        var embeddings = new UsageMeteringEmbeddingGenerator(
            new DeterministicHashEmbeddingGenerator(ragOptions.Value.Embeddings.Dimensions),
            accessor,
            tracker,
            ragOptions,
            NullLogger<UsageMeteringEmbeddingGenerator>.Instance);

        var service = new RagService(
            new MarkdownAwareTextChunker(ragOptions),
            embeddings,
            new InMemoryVectorStore(),
            chat,
            accessor,
            ragOptions,
            aiOptions);

        return (service, accessor, chat, tracker);
    }

    [Fact]
    public async Task CrossTenantIsolation_TenantBAdminCannotSeeTenantADocs()
    {
        var (service, accessor, chat, _) = BuildHarness();

        accessor.Current = new TenantContext("tenant-a", "alice", ["admin"]);
        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Acme Secret Roadmap",
            Content: "Project Falcon launches in Q4 with token budget 10M.",
            DocumentId: "secret-roadmap",
            AllowedRoles: ["*"]));

        accessor.Current = new TenantContext("tenant-b", "bob", ["admin"]);
        var docs = await service.ListDocumentsAsync();
        var search = await service.SearchAsync(new RagSearchRequest("Project Falcon Q4"));
        var query = await service.QueryAsync(new RagQueryRequest("When does Project Falcon launch?"));

        Assert.Empty(docs);
        Assert.Equal(0, search.TotalHits);
        Assert.False(query.Grounded);
        Assert.Empty(query.Citations);
        Assert.Equal(RagService.NoAuthorizedContextModel, query.ModelUsed);
        Assert.Equal(0, chat.CallCount);
    }

    [Fact]
    public async Task SameTenantRbac_UserBlockedWithZeroLlmCalls_FinanceGetsCitedAnswer()
    {
        var (service, accessor, chat, _) = BuildHarness();

        accessor.Current = new TenantContext("acme", "cfo", ["finance", "admin"]);
        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Enterprise Refund Policy",
            Content: "Refunds under $5,000 for INV-4421 require finance approval within 2 days.",
            DocumentId: "refund-policy",
            AllowedRoles: ["finance", "admin"]));

        // Unauthorized role within the SAME tenant: zero hits & zero LLM calls.
        accessor.Current = new TenantContext("acme", "support-rep", ["user"]);
        var blocked = await service.QueryAsync(new RagQueryRequest("What is the refund approval threshold for INV-4421?"));
        Assert.False(blocked.Grounded);
        Assert.Empty(blocked.Citations);
        Assert.Equal(0, chat.CallCount);

        // Authorized role gets grounded response + verified citation [1].
        accessor.Current = new TenantContext("acme", "analyst", ["finance"]);
        var allowed = await service.QueryAsync(new RagQueryRequest("What is the refund approval threshold for INV-4421?"));
        Assert.True(allowed.Grounded);
        Assert.Equal(1, chat.CallCount);
        Assert.Single(allowed.Citations);
        Assert.Equal(1, allowed.Citations[0].Index);
        Assert.Equal("refund-policy", allowed.Citations[0].DocumentId);
        Assert.Equal("rag-v1.0", allowed.PromptVersion);
    }

    [Fact]
    public async Task WildcardAndEmptyRoles_BehaveFailClosed()
    {
        var (service, accessor, chat, _) = BuildHarness();

        accessor.Current = new TenantContext("acme", "admin", ["admin"]);
        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Public Onboarding Guide",
            Content: "Welcome to Acme workspace. Use SSO to sign in.",
            DocumentId: "onboarding",
            AllowedRoles: ["*"]));

        // Empty roles fail closed even for wildcard "*" documents.
        accessor.Current = new TenantContext("acme", "anonymous", []);
        var emptyDocs = await service.ListDocumentsAsync();
        var emptyQuery = await service.QueryAsync(new RagQueryRequest("How do I sign in?"));
        Assert.Empty(emptyDocs);
        Assert.False(emptyQuery.Grounded);
        Assert.Equal(0, chat.CallCount);

        // Regular user in the same tenant CAN see wildcard doc.
        accessor.Current = new TenantContext("acme", "new-hire", ["user"]);
        var userDocs = await service.ListDocumentsAsync();
        Assert.Single(userDocs);
        Assert.Equal("onboarding", userDocs[0].DocumentId);

        // Another tenant still CANNOT see wildcard doc.
        accessor.Current = new TenantContext("beta", "beta-user", ["user", "admin"]);
        var betaDocs = await service.ListDocumentsAsync();
        Assert.Empty(betaDocs);
    }

    [Fact]
    public async Task CrossTenantDelete_DoesNotRemoveOtherTenantDocument()
    {
        var (service, accessor, _, _) = BuildHarness();

        accessor.Current = new TenantContext("tenant-a", "alice", ["admin"]);
        await service.IngestAsync(new IngestDocumentRequest(
            Title: "Shared ID Doc",
            Content: "Tenant A critical runbook data.",
            DocumentId: "doc-shared-id",
            AllowedRoles: ["*"]));

        accessor.Current = new TenantContext("tenant-b", "eve", ["admin"]);
        await service.DeleteDocumentAsync("doc-shared-id");

        accessor.Current = new TenantContext("tenant-a", "alice", ["admin"]);
        var docs = await service.ListDocumentsAsync();
        Assert.Single(docs);
        Assert.Equal("doc-shared-id", docs[0].DocumentId);
    }

    [Fact]
    public async Task ReIngestion_RemovesStaleTrailingChunks()
    {
        var ragOptions = Options.Create(new RagOptions
        {
            Chunking = new ChunkingConfig { ChunkSizeChars = 120, ChunkOverlapChars = 20, MinChunkChars = 10 }
        });
        var aiOptions = Options.Create(new AiProviderOptions());
        var accessor = new TenantContextAccessor { Current = new TenantContext("acme", "admin", ["admin"]) };
        var store = new InMemoryVectorStore();
        var service = new RagService(
            new MarkdownAwareTextChunker(ragOptions),
            new DeterministicHashEmbeddingGenerator(ragOptions.Value.Embeddings.Dimensions),
            store,
            FakeChatClient.Returning("ok"),
            accessor,
            ragOptions,
            aiOptions);

        var longContent = "# Section 1\n" + new string('A', 100) + "\n\n# Section 2\n" + new string('B', 100) + "\n\n# Section 3\n" + new string('C', 100);
        var first = await service.IngestAsync(new IngestDocumentRequest("Manual", longContent, DocumentId: "manual-1"));
        Assert.True(first.ChunksIndexed >= 3);

        var second = await service.IngestAsync(new IngestDocumentRequest("Manual", "# Only Section\nShort updated content.", DocumentId: "manual-1"));
        Assert.Equal(1, second.ChunksIndexed);

        var docs = await service.ListDocumentsAsync();
        Assert.Single(docs);
        Assert.Equal(1, docs[0].ChunkCount);
    }
}
