using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Rag;
using TenantCopilot.Core.Services;
using TenantCopilot.Tests.Fakes;

namespace TenantCopilot.Tests;

public sealed class LiveQdrantFactAttribute : FactAttribute
{
    public LiveQdrantFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("RUN_LIVE_QDRANT_TESTS"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = "Set RUN_LIVE_QDRANT_TESTS=true (or run ./scripts/verify-qdrant.ps1) to execute live Qdrant Docker integration tests.";
        }
    }
}

public sealed class QdrantLiveIntegrationTests
{
    [LiveQdrantFact]
    public async Task LiveQdrant_FullMultiTenantHybridRagAndRbacRoundtrip()
    {
        var endpoint = Environment.GetEnvironmentVariable("QDRANT_ENDPOINT") ?? "http://localhost:6333";
        var collectionName = $"tc_live_test_{Guid.NewGuid():N}";
        using var cleanupClient = new HttpClient { BaseAddress = new Uri(endpoint.TrimEnd('/') + "/") };
        using var store = new QdrantVectorStore(endpoint, collectionName, 256, null, NullLogger<QdrantVectorStore>.Instance);

        var ragOptions = Options.Create(new RagOptions());
        var aiOptions = Options.Create(new AiProviderOptions());
        var accessor = new TenantContextAccessor();
        var chat = FakeChatClient.Returning("Finance approves refunds under $5,000 [1].");

        var service = new RagService(
            new MarkdownAwareTextChunker(ragOptions),
            new DeterministicHashEmbeddingGenerator(256),
            store,
            chat,
            accessor,
            ragOptions,
            aiOptions);

        try
        {
            accessor.Current = new TenantContext("acme", "cfo", ["finance", "admin"]);
            var first = await service.IngestAsync(new IngestDocumentRequest(
                Title: "Enterprise Refund Policy",
                Content: "# Thresholds\nInvoice INV-4421 refunds under $5,000 require finance approval.",
                DocumentId: "refund-policy",
                AllowedRoles: ["finance", "admin"],
                Source: "docs/finance/refunds.md",
                Tags: ["finance"]));

            Assert.False(first.Skipped);
            Assert.True(first.ChunksIndexed >= 1);

            // Idempotent fingerprint skip works against live Qdrant
            var second = await service.IngestAsync(new IngestDocumentRequest(
                Title: "Enterprise Refund Policy",
                Content: "# Thresholds\nInvoice INV-4421 refunds under $5,000 require finance approval.",
                DocumentId: "refund-policy",
                AllowedRoles: ["finance", "admin"],
                Source: "docs/finance/refunds.md",
                Tags: ["finance"]));
            Assert.True(second.Skipped);

            // Cross-tenant isolation
            accessor.Current = new TenantContext("beta", "beta-admin", ["admin"]);
            var betaDocs = await service.ListDocumentsAsync();
            Assert.Empty(betaDocs);

            // Same-tenant RBAC isolation + delete protection
            accessor.Current = new TenantContext("acme", "support", ["user"]);
            var userQuery = await service.QueryAsync(new RagQueryRequest("INV-4421 refund approval"));
            Assert.False(userQuery.Grounded);
            Assert.Equal(0, chat.CallCount);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DeleteDocumentAsync("refund-policy"));

            // Authorized finance query returns grounded citation
            accessor.Current = new TenantContext("acme", "analyst", ["finance"]);
            var financeQuery = await service.QueryAsync(new RagQueryRequest("INV-4421 refund approval", SourcePrefix: "docs/finance/"));
            Assert.True(financeQuery.Grounded);
            Assert.Single(financeQuery.Citations);
            Assert.Equal(1, chat.CallCount);

            // Authorized delete cleans up document
            await service.DeleteDocumentAsync("refund-policy");
            Assert.Empty(await service.ListDocumentsAsync());
        }
        finally
        {
            await cleanupClient.DeleteAsync($"collections/{Uri.EscapeDataString(collectionName)}");
        }
    }
}
