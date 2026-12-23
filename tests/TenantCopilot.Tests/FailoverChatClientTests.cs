using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Tests.Fakes;
using FailoverChatClient = TenantCopilot.Core.Middleware.FailoverChatClient;

namespace TenantCopilot.Tests;

public sealed class FailoverChatClientTests
{
    [Fact]
    public async Task PrimaryThrows_TransparentlyFailsOverAndMarksFlag()
    {
        var primary = FakeChatClient.Failing(new HttpRequestException("503 Service Unavailable"));
        var fallback = FakeChatClient.Returning("fallback answer", modelId: "llama3.2");

        using var client = new FailoverChatClient(
            primary,
            fallback,
            "Gemini",
            "Ollama",
            TimeSpan.FromSeconds(5),
            NullLogger<FailoverChatClient>.Instance);

        var response = await client.GetResponseAsync("hello");

        Assert.Equal("fallback answer", response.Text);
        Assert.Equal("llama3.2", response.ModelId);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(1, fallback.CallCount);
        Assert.NotNull(response.AdditionalProperties);
        Assert.Equal(true, response.AdditionalProperties[UsageMeteringChatClient.UsedFallbackKey]);
        Assert.Equal("Ollama", response.AdditionalProperties[UsageMeteringChatClient.ProviderKey]);
    }

    [Fact]
    public async Task CallerCancellation_DoesNotFailOver()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var primary = FakeChatClient.Returning("should not run");
        var fallback = FakeChatClient.Returning("must not be called");

        using var client = new FailoverChatClient(
            primary,
            fallback,
            "Gemini",
            "Ollama",
            TimeSpan.FromSeconds(5),
            NullLogger<FailoverChatClient>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetResponseAsync("hello", cancellationToken: cts.Token));

        Assert.Equal(0, fallback.CallCount);
    }

    [Fact]
    public async Task PrimaryStreamFailsBeforeFirstChunk_FailsOverToFallbackStream()
    {
        var primary = new FakeChatClient(streamHandler: (_, _, _) => FailingStream());
        var fallback = FakeChatClient.Returning("fallback");

        using var client = new FailoverChatClient(
            primary,
            fallback,
            "Gemini",
            "Ollama",
            TimeSpan.FromSeconds(5),
            NullLogger<FailoverChatClient>.Instance);

        var parts = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync("hello"))
        {
            parts.Add(update);
        }

        Assert.Equal("hello world", string.Concat(parts.Select(p => p.Text)));
        Assert.All(parts, p =>
            Assert.Equal(true, p.AdditionalProperties?[UsageMeteringChatClient.UsedFallbackKey]));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> FailingStream()
    {
        await Task.Yield();
        throw new InvalidOperationException("Upstream stream crashed");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }
}
