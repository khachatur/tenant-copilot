using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Services;

namespace TenantCopilot.Tests;

public sealed class RagApiIntegrationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public RagApiIntegrationTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Health_IncludesRagProviderMetadata()
    {
        var response = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"vectorStoreProvider\":\"InMemory\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"embeddingProvider\":\"Mock\"", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FullMultiTenantRagRbacLifecycle_WorksEndToEnd()
    {
        var tenantA = $"acme-{Guid.NewGuid():N}";
        var tenantB = $"beta-{Guid.NewGuid():N}";

        // 1. Ingest finance-only doc into tenantA
        using (var ingestReq = CreateRequest(HttpMethod.Post, "/api/rag/documents", tenantA, "finance,admin",
                   new IngestDocumentRequest(
                       Title: "Refund Policy 2026",
                       Content: "# Approvals\nInvoice INV-9001 refunds under $5,000 require finance manager sign-off.",
                       DocumentId: "policy-refunds",
                       AllowedRoles: ["finance", "admin"],
                       Source: "docs/finance/refunds.md",
                       Tags: ["finance"])))
        {
            var ingestResp = await _client.SendAsync(ingestReq);
            Assert.Equal(HttpStatusCode.OK, ingestResp.StatusCode);
            var ingested = await ingestResp.Content.ReadFromJsonAsync<IngestDocumentResponse>();
            Assert.NotNull(ingested);
            Assert.Equal(tenantA, ingested.TenantId);
            Assert.True(ingested.ChunksIndexed >= 1);
        }

        // 2. Same tenant with unauthorized "user" role sees 0 documents and gets ungrounded fast-path response
        using (var listReq = CreateRequest(HttpMethod.Get, "/api/rag/documents", tenantA, "user"))
        {
            var docs = await (await _client.SendAsync(listReq)).Content.ReadFromJsonAsync<List<DocumentSummary>>();
            Assert.NotNull(docs);
            Assert.Empty(docs);
        }

        using (var deniedQueryReq = CreateRequest(HttpMethod.Post, "/api/rag/query", tenantA, "user",
                   new RagQueryRequest("What is the INV-9001 refund approval rule?")))
        {
            var denied = await (await _client.SendAsync(deniedQueryReq)).Content.ReadFromJsonAsync<RagQueryResponse>();
            Assert.NotNull(denied);
            Assert.False(denied.Grounded);
            Assert.Empty(denied.Citations);
            Assert.Equal(RagService.NoAuthorizedContextModel, denied.ModelUsed);
        }

        // 3. Cross-tenant admin in tenantB sees 0 documents from tenantA
        using (var crossListReq = CreateRequest(HttpMethod.Get, "/api/rag/documents", tenantB, "admin"))
        {
            var docs = await (await _client.SendAsync(crossListReq)).Content.ReadFromJsonAsync<List<DocumentSummary>>();
            Assert.NotNull(docs);
            Assert.Empty(docs);
        }

        // 4. Authorized "finance" role in tenantA finds doc via hybrid search and gets cited answer
        using (var searchReq = CreateRequest(HttpMethod.Post, "/api/rag/search", tenantA, "finance",
                   new RagSearchRequest("INV-9001 refund", TopK: 3)))
        {
            var search = await (await _client.SendAsync(searchReq)).Content.ReadFromJsonAsync<RagSearchResponse>();
            Assert.NotNull(search);
            Assert.Equal(1, search.TotalHits);
            Assert.Equal("policy-refunds", search.Hits[0].DocumentId);
        }

        using (var queryReq = CreateRequest(HttpMethod.Post, "/api/rag/query", tenantA, "finance",
                   new RagQueryRequest("What is the INV-9001 refund approval rule?")))
        {
            var query = await (await _client.SendAsync(queryReq)).Content.ReadFromJsonAsync<RagQueryResponse>();
            Assert.NotNull(query);
            Assert.True(query.Grounded);
            Assert.Single(query.Citations);
            Assert.Equal("policy-refunds", query.Citations[0].DocumentId);
            Assert.Contains("[1]", query.Answer);
        }

        // 5. Usage summary for tenantA includes both embedding and chat calls
        var usage = await _client.GetFromJsonAsync<TenantUsageSummary>($"/api/usage/{tenantA}");
        Assert.NotNull(usage);
        Assert.True(usage.TotalCalls >= 4);
        Assert.True(usage.TotalTokens > 0);

        // 6. Delete document in tenantA
        using (var deleteReq = CreateRequest(HttpMethod.Delete, "/api/rag/documents/policy-refunds", tenantA, "admin"))
        {
            var deleteResp = await _client.SendAsync(deleteReq);
            Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);
        }

        using (var afterDeleteList = CreateRequest(HttpMethod.Get, "/api/rag/documents", tenantA, "admin"))
        {
            var docs = await (await _client.SendAsync(afterDeleteList)).Content.ReadFromJsonAsync<List<DocumentSummary>>();
            Assert.NotNull(docs);
            Assert.Empty(docs);
        }
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string url,
        string tenantId,
        string roles,
        object? payload = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Tenant-Id", tenantId);
        request.Headers.Add("X-User-Id", "integration-tester");
        request.Headers.Add("X-User-Roles", roles);

        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload);
        }

        return request;
    }
}
