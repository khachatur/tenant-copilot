using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using TenantCopilot.Core.Models;

namespace TenantCopilot.Tests;

public sealed class ApiIntegrationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public ApiIntegrationTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Health_ReturnsOkWithConfiguredMockProvider()
    {
        var response = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"healthy\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"primaryProvider\":\"Mock\"", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TriageAndUsage_MetersCallsPerTenantHeader()
    {
        var tenantId = $"tenant-{Guid.NewGuid():N}";

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/triage")
        {
            Content = JsonContent.Create(new TriageRequest("Possible unauthorized breach on our API keys!"))
        };
        request.Headers.Add("X-Tenant-Id", tenantId);

        var triageHttp = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, triageHttp.StatusCode);

        var triage = await triageHttp.Content.ReadFromJsonAsync<TriageResponse>();
        Assert.NotNull(triage);
        Assert.Equal("Security", triage.Result.Category);
        Assert.Equal("Critical", triage.Result.Priority);
        Assert.True(triage.Result.NeedsHumanReview);
        Assert.Equal("triage-v1.0", triage.PromptVersion);

        var usageHttp = await _client.GetAsync($"/api/usage/{tenantId}");
        Assert.Equal(HttpStatusCode.OK, usageHttp.StatusCode);

        var usage = await usageHttp.Content.ReadFromJsonAsync<TenantUsageSummary>();
        Assert.NotNull(usage);
        Assert.Equal(tenantId, usage.TenantId);
        Assert.Equal(1, usage.TotalCalls);
        Assert.True(usage.TotalTokens > 0);
        Assert.True(usage.TotalEstimatedCostUsd > 0);
    }

    [Fact]
    public async Task ChatStream_ReturnsServerSentEvents()
    {
        var tenantId = $"stream-{Guid.NewGuid():N}";

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream")
        {
            Content = JsonContent.Create(new ChatRequest("Explain Microsoft.Extensions.AI"))
        };
        request.Headers.Add("X-Tenant-Id", tenantId);

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var payload = await response.Content.ReadAsStringAsync();
        Assert.Contains("data:", payload);
        Assert.Contains("event: done", payload);

        var combined = string.Concat(
            payload.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.StartsWith("data: ", StringComparison.Ordinal) && line != "data: {}")
                .Select(line => JsonDocument.Parse(line["data: ".Length..]).RootElement.GetProperty("delta").GetString()));

        Assert.Contains("[Demo Mode]", combined);
    }

    [Fact]
    public async Task Triage_EmptyMessage_ReturnsBadRequest()
    {
        var response = await _client.PostAsJsonAsync("/api/triage", new TriageRequest("   "));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
