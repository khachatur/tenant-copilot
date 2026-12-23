using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace TenantCopilot.Core.Middleware;

/// <summary>
/// Resilience middleware adding per-call timeout and transparent failover to a secondary
/// <see cref="IChatClient"/> when the primary provider throws a transient/provider error.
/// Caller-initiated cancellations are NEVER swallowed or failed over.
/// </summary>
public sealed class FailoverChatClient : DelegatingChatClient
{
    private readonly IChatClient? _fallbackClient;
    private readonly string _primaryProviderName;
    private readonly string? _fallbackProviderName;
    private readonly TimeSpan _timeout;
    private readonly ILogger<FailoverChatClient> _logger;

    public FailoverChatClient(
        IChatClient primaryClient,
        IChatClient? fallbackClient,
        string primaryProviderName,
        string? fallbackProviderName,
        TimeSpan timeout,
        ILogger<FailoverChatClient> logger)
        : base(primaryClient)
    {
        _fallbackClient = fallbackClient;
        _primaryProviderName = primaryProviderName;
        _fallbackProviderName = fallbackProviderName;
        _timeout = timeout;
        _logger = logger;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var messageList = messages as IList<ChatMessage> ?? messages.ToList();

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_timeout);

            var response = await base.GetResponseAsync(messageList, options, timeoutCts.Token);
            response.AdditionalProperties ??= new AdditionalPropertiesDictionary();
            response.AdditionalProperties[UsageMeteringChatClient.UsedFallbackKey] = false;
            response.AdditionalProperties[UsageMeteringChatClient.ProviderKey] = _primaryProviderName;
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (_fallbackClient is not null)
        {
            _logger.LogWarning(
                ex,
                "Primary AI provider {PrimaryProvider} failed; failing over to {FallbackProvider}.",
                _primaryProviderName,
                _fallbackProviderName);

            using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            fallbackCts.CancelAfter(_timeout);

            var fallbackResponse = await _fallbackClient.GetResponseAsync(messageList, options, fallbackCts.Token);
            fallbackResponse.AdditionalProperties ??= new AdditionalPropertiesDictionary();
            fallbackResponse.AdditionalProperties[UsageMeteringChatClient.UsedFallbackKey] = true;
            fallbackResponse.AdditionalProperties[UsageMeteringChatClient.ProviderKey] = _fallbackProviderName ?? "Fallback";
            return fallbackResponse;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var messageList = messages as IList<ChatMessage> ?? messages.ToList();
        var emittedAny = false;
        var shouldFallback = false;
        Exception? primaryError = null;

        IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            enumerator = base.GetStreamingResponseAsync(messageList, options, timeoutCts.Token).GetAsyncEnumerator(timeoutCts.Token);
            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (!emittedAny && _fallbackClient is not null)
                {
                    shouldFallback = true;
                    primaryError = ex;
                    break;
                }

                if (!moved)
                {
                    break;
                }

                emittedAny = true;
                var update = enumerator.Current;
                update.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                update.AdditionalProperties[UsageMeteringChatClient.UsedFallbackKey] = false;
                update.AdditionalProperties[UsageMeteringChatClient.ProviderKey] = _primaryProviderName;
                yield return update;
            }
        }
        finally
        {
            if (enumerator is not null)
            {
                await enumerator.DisposeAsync();
            }
        }

        if (!shouldFallback || _fallbackClient is null)
        {
            yield break;
        }

        _logger.LogWarning(
            primaryError,
            "Primary streaming AI provider {PrimaryProvider} failed before first chunk; failing over to {FallbackProvider}.",
            _primaryProviderName,
            _fallbackProviderName);

        using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        fallbackCts.CancelAfter(_timeout);

        await foreach (var update in _fallbackClient.GetStreamingResponseAsync(messageList, options, fallbackCts.Token))
        {
            update.AdditionalProperties ??= new AdditionalPropertiesDictionary();
            update.AdditionalProperties[UsageMeteringChatClient.UsedFallbackKey] = true;
            update.AdditionalProperties[UsageMeteringChatClient.ProviderKey] = _fallbackProviderName ?? "Fallback";
            yield return update;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fallbackClient?.Dispose();
        }

        base.Dispose(disposing);
    }
}
