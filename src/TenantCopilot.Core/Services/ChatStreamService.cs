using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Prompts;

namespace TenantCopilot.Core.Services;

public sealed class ChatStreamService
{
    private readonly IChatClient _chatClient;
    private readonly IOptions<AiProviderOptions> _options;

    public ChatStreamService(IChatClient chatClient, IOptions<AiProviderOptions> options)
    {
        _chatClient = chatClient;
        _options = options;
    }

    public async IAsyncEnumerable<string> StreamReplyAsync(
        string message,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, PromptRegistry.ChatSystemPrompt),
            new(ChatRole.User, PromptRegistry.WrapUserInput(message))
        };

        var chatOptions = new ChatOptions
        {
            Temperature = _options.Value.Temperature,
            MaxOutputTokens = _options.Value.MaxOutputTokens
        };

        await foreach (var update in _chatClient.GetStreamingResponseAsync(messages, chatOptions, cancellationToken))
        {
            if (!string.IsNullOrEmpty(update.Text))
            {
                yield return update.Text;
            }
        }
    }
}
