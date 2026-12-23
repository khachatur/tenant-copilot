using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;
using TenantCopilot.Tests.Fakes;

namespace TenantCopilot.Tests;

public sealed class UsageMeteringMiddlewareTests
{
    [Fact]
    public async Task MetersTokensCostLatencyAndIsolatesTenants()
    {
        var inner = FakeChatClient.Returning(
            text: "Test reply",
            modelId: "gemini-2.5-flash",
            inputTokens: 1_000,
            outputTokens: 500);

        var accessor = new TenantContextAccessor();
        var tracker = new InMemoryUsageTracker();
        var options = Options.Create(new AiProviderOptions
        {
            Primary = new ProviderConfig
            {
                Provider = "Gemini",
                Model = "gemini-2.5-flash",
                InputCostPer1MTokens = 1.00m,
                OutputCostPer1MTokens = 2.00m
            }
        });

        using var client = new UsageMeteringChatClient(
            inner,
            accessor,
            tracker,
            options,
            NullLogger<UsageMeteringChatClient>.Instance);

        accessor.Current = new TenantContext("tenant-a", "user-1", ["user"]);
        await client.GetResponseAsync("Hello A1");
        await client.GetResponseAsync("Hello A2");

        accessor.Current = new TenantContext("tenant-b", "user-2", ["admin"]);
        await client.GetResponseAsync("Hello B1");

        var summaryA = tracker.GetSummary("tenant-a");
        var summaryB = tracker.GetSummary("tenant-b");

        Assert.Equal(2, summaryA.TotalCalls);
        Assert.Equal(2_000, summaryA.TotalInputTokens);
        Assert.Equal(1_000, summaryA.TotalOutputTokens);
        Assert.Equal(3_000, summaryA.TotalTokens);
        // Per call: (1000/1M)*1.00 + (500/1M)*2.00 = 0.001 + 0.001 = 0.002 -> 2 calls = 0.004
        Assert.Equal(0.004m, summaryA.TotalEstimatedCostUsd);
        Assert.True(summaryA.AverageLatencyMs >= 0);

        Assert.Equal(1, summaryB.TotalCalls);
        Assert.Equal(1_500, summaryB.TotalTokens);
        Assert.Equal(0.002m, summaryB.TotalEstimatedCostUsd);
    }

    [Fact]
    public async Task StreamingCall_CapturesUsageContentFromFinalUpdate()
    {
        var inner = new FakeChatClient(streamHandler: (_, _, _) => StreamWithUsage());
        var accessor = new TenantContextAccessor { Current = new TenantContext("stream-tenant", "u1", ["user"]) };
        var tracker = new InMemoryUsageTracker();
        var options = Options.Create(new AiProviderOptions
        {
            Primary = new ProviderConfig
            {
                Provider = "Gemini",
                Model = "gemini-2.5-flash",
                InputCostPer1MTokens = 1.00m,
                OutputCostPer1MTokens = 4.00m
            }
        });

        using var client = new UsageMeteringChatClient(
            inner,
            accessor,
            tracker,
            options,
            NullLogger<UsageMeteringChatClient>.Instance);

        var chunks = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync("hi"))
        {
            if (!string.IsNullOrEmpty(update.Text))
            {
                chunks.Add(update.Text);
            }
        }

        Assert.Equal("hello world", string.Concat(chunks));

        var summary = tracker.GetSummary("stream-tenant");
        Assert.Equal(1, summary.TotalCalls);
        Assert.Equal(500, summary.TotalInputTokens);
        Assert.Equal(250, summary.TotalOutputTokens);
        Assert.Equal(750, summary.TotalTokens);
        // (500/1M)*1.0 + (250/1M)*4.0 = 0.0005 + 0.001 = 0.0015
        Assert.Equal(0.0015m, summary.TotalEstimatedCostUsd);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamWithUsage()
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "hello ") { ModelId = "gemini-2.5-flash" };
        yield return new ChatResponseUpdate(ChatRole.Assistant, "world") { ModelId = "gemini-2.5-flash" };
        yield return new ChatResponseUpdate(ChatRole.Assistant,
        [
            new UsageContent(new UsageDetails
            {
                InputTokenCount = 500,
                OutputTokenCount = 250,
                TotalTokenCount = 750
            })
        ])
        {
            ModelId = "gemini-2.5-flash"
        };
    }
}
