using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using TenantCopilot.Core.Agents;
using TenantCopilot.Core.Models;

namespace TenantCopilot.Core.Middleware;

/// <summary>
/// Built-in zero-key local demo provider so the full API, structured outputs,
/// streaming SSE, Hybrid RAG citations, and metering middleware work immediately
/// before configuring Gemini/Ollama.
/// </summary>
public sealed partial class DemoChatClient : IChatClient
{
    private readonly string _modelId;

    public DemoChatClient(string modelId = "demo-local-v1")
    {
        _modelId = modelId;
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var messageList = messages as IList<ChatMessage> ?? messages.ToList();
        var userText = ExtractLastUserMessage(messageList);

        // Agent tool-calling mode for Day 4 zero-key local execution.
        if (options?.Tools is { Count: > 0 } && options.ResponseFormat is not ChatResponseFormatJson)
        {
            return Task.FromResult(BuildAgentResponse(messageList, userText));
        }

        var isStructuredJson = options?.ResponseFormat is ChatResponseFormatJson;

        var replyText = isStructuredJson
            ? BuildTriageJson(userText)
            : userText.Contains("<retrieved_context>", StringComparison.OrdinalIgnoreCase)
                ? BuildRagAnswer(userText)
                : BuildChatText(userText);

        var inputTokens = EstimateTokens(string.Join(' ', messageList.Select(m => m.Text)));
        var outputTokens = EstimateTokens(replyText);

        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, replyText))
        {
            ModelId = _modelId,
            Usage = new UsageDetails
            {
                InputTokenCount = inputTokens,
                OutputTokenCount = outputTokens,
                TotalTokenCount = inputTokens + outputTokens
            }
        };

        return Task.FromResult(response);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var userText = ExtractLastUserMessage(messages);
        var replyText = userText.Contains("<retrieved_context>", StringComparison.OrdinalIgnoreCase)
            ? BuildRagAnswer(userText)
            : BuildChatText(userText);
        var inputTokens = EstimateTokens(string.Join(' ', messages.Select(m => m.Text)));
        var outputTokens = EstimateTokens(replyText);

        var words = replyText.Split(' ');
        for (var i = 0; i < words.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = i == 0 ? words[i] : " " + words[i];
            yield return new ChatResponseUpdate(ChatRole.Assistant, chunk)
            {
                ModelId = _modelId
            };
            await Task.Delay(15, cancellationToken);
        }

        yield return new ChatResponseUpdate(ChatRole.Assistant,
        [
            new UsageContent(new UsageDetails
            {
                InputTokenCount = inputTokens,
                OutputTokenCount = outputTokens,
                TotalTokenCount = inputTokens + outputTokens
            })
        ])
        {
            ModelId = _modelId
        };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    private static string ExtractLastUserMessage(IEnumerable<ChatMessage> messages) =>
        messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;

    private static string BuildTriageJson(string userText)
    {
        var lower = userText.ToLowerInvariant();

        TicketTriageResult result;
        if (lower.Contains("breach") || lower.Contains("hacked") || lower.Contains("unauthorized") || lower.Contains("leak"))
        {
            result = new TicketTriageResult
            {
                Category = "Security",
                Priority = "Critical",
                Summary = "Potential security incident or unauthorized access reported by customer.",
                SuggestedActions =
                [
                    "Revoke affected API keys and active sessions immediately.",
                    "Inspect audit logs for anomalous access across the tenant.",
                    "Notify the security on-call team."
                ],
                Confidence = 0.91,
                NeedsHumanReview = false
            };
        }
        else if (lower.Contains("outage") || lower.Contains("down") || Http500Regex().IsMatch(userText) || lower.Contains("timeout"))
        {
            result = new TicketTriageResult
            {
                Category = "Technical",
                Priority = "Critical",
                Summary = "Customer reports a production outage or severe availability degradation.",
                SuggestedActions =
                [
                    "Check service health metrics and recent deployments.",
                    "Capture failing correlation IDs and tenant logs.",
                    "Send an immediate status update to the customer."
                ],
                Confidence = 0.88,
                NeedsHumanReview = false
            };
        }
        else if (lower.Contains("invoice") || lower.Contains("refund") || lower.Contains("billing") || lower.Contains("charge"))
        {
            result = new TicketTriageResult
            {
                Category = "Billing",
                Priority = "Medium",
                Summary = "Customer has an inquiry regarding billing, invoices, or charges.",
                SuggestedActions =
                [
                    "Verify the tenant's latest invoice and payment status.",
                    "Confirm subscription tier and any prorated adjustments."
                ],
                Confidence = 0.86,
                NeedsHumanReview = false
            };
        }
        else if (lower.Contains("unclear") || lower.Contains("maybe") || lower.Contains("weird") || userText.Length < 25)
        {
            result = new TicketTriageResult
            {
                Category = "General",
                Priority = "Medium",
                Summary = "Ambiguous request that lacks enough technical detail for automated routing.",
                SuggestedActions =
                [
                    "Request reproduction steps, error messages, and timestamps from the customer."
                ],
                Confidence = 0.42,
                NeedsHumanReview = false
            };
        }
        else
        {
            result = new TicketTriageResult
            {
                Category = "Technical",
                Priority = "Medium",
                Summary = "General technical support question routed for standard investigation.",
                SuggestedActions =
                [
                    "Review tenant configuration and recent activity logs.",
                    "Respond with relevant documentation or follow-up questions."
                ],
                Confidence = 0.81,
                NeedsHumanReview = false
            };
        }

        return JsonSerializer.Serialize(result);
    }

    private static string BuildChatText(string userText)
    {
        var snippet = userText
            .Replace("<user_input>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("</user_input>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim();

        if (snippet.Length > 80)
        {
            snippet = snippet[..80] + "...";
        }

        return $"[Demo Mode] Received your prompt: \"{snippet}\". " +
               "This response is streamed token-by-token through TenantCopilot's Microsoft.Extensions.AI pipeline " +
               "(FailoverChatClient -> UsageMeteringChatClient -> SSE). " +
               "Configure Ai:Primary:Provider to Gemini or Ollama to switch providers without changing a single line of business code.";
    }

    private static string BuildRagAnswer(string userText)
    {
        var matches = SourceBlockRegex().Matches(userText);
        if (matches.Count == 0)
        {
            return "I do not have enough authorized information in the retrieved context to answer this question.";
        }

        var first = matches[0];
        var firstIndex = first.Groups["index"].Value;
        var firstTitle = first.Groups["title"].Value;
        var firstExcerpt = CompactExcerpt(first.Groups["body"].Value, 220);

        if (matches.Count >= 2)
        {
            var second = matches[1];
            var secondIndex = second.Groups["index"].Value;
            var secondTitle = second.Groups["title"].Value;
            var secondExcerpt = CompactExcerpt(second.Groups["body"].Value, 160);

            return $"[Demo RAG Mode] Based on the authorized tenant documents:\n" +
                   $"- {firstExcerpt} [{firstIndex}] ({firstTitle})\n" +
                   $"- Additional context: {secondExcerpt} [{secondIndex}] ({secondTitle})";
        }

        return $"[Demo RAG Mode] Based on \"{firstTitle}\": {firstExcerpt} [{firstIndex}]";
    }

    private static string CompactExcerpt(string body, int maxLength)
    {
        var normalized = Regex.Replace(body.Trim(), @"\s+", " ");
        return normalized.Length <= maxLength
            ? normalized
            : normalized[..maxLength].TrimEnd() + "...";
    }

    private ChatResponse BuildAgentResponse(IList<ChatMessage> messages, string userText)
    {
        var cleanedUserText = userText
            .Replace("<user_input>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("</user_input>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim();
        var lower = cleanedUserText.ToLowerInvariant();

        var toolResults = messages
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .ToList();
        var calledToolNames = messages
            .SelectMany(m => m.Contents.OfType<FunctionCallContent>())
            .Select(c => c.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var invoiceMatch = InvoiceIdRegex().Match(cleanedUserText);
        var keyMatch = ApiKeyIdRegex().Match(cleanedUserText);
        var wantsRefund = lower.Contains("refund");
        var wantsRevoke = lower.Contains("revoke");
        var wantsPolicy = lower.Contains("policy") || lower.Contains("threshold");
        var wantsUsage = lower.Contains("usage") || lower.Contains("token") || lower.Contains("cost");

        // Step 1: initial read/action calls
        if (toolResults.Count == 0)
        {
            var calls = new List<AIContent>();
            if (wantsRevoke && keyMatch.Success)
            {
                calls.Add(new FunctionCallContent(
                    callId: "demo-call-1",
                    name: AgentToolCatalog.RevokeApiKey,
                    arguments: new Dictionary<string, object?>
                    {
                        ["keyId"] = keyMatch.Value,
                        ["reason"] = cleanedUserText
                    }));
            }
            else if (invoiceMatch.Success)
            {
                calls.Add(new FunctionCallContent(
                    callId: "demo-call-1",
                    name: AgentToolCatalog.GetInvoiceStatus,
                    arguments: new Dictionary<string, object?>
                    {
                        ["invoiceId"] = invoiceMatch.Value.ToUpperInvariant()
                    }));

                if (wantsPolicy)
                {
                    calls.Add(new FunctionCallContent(
                        callId: "demo-call-2",
                        name: AgentToolCatalog.SearchKnowledgeBase,
                        arguments: new Dictionary<string, object?>
                        {
                            ["query"] = cleanedUserText,
                            ["topK"] = 3
                        }));
                }
            }
            else if (wantsUsage)
            {
                calls.Add(new FunctionCallContent(
                    callId: "demo-call-1",
                    name: AgentToolCatalog.GetTenantUsage,
                    arguments: new Dictionary<string, object?>()));
            }
            else
            {
                calls.Add(new FunctionCallContent(
                    callId: "demo-call-1",
                    name: AgentToolCatalog.SearchKnowledgeBase,
                    arguments: new Dictionary<string, object?>
                    {
                        ["query"] = cleanedUserText,
                        ["topK"] = 3
                    }));
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, calls))
            {
                ModelId = _modelId,
                Usage = new UsageDetails
                {
                    InputTokenCount = EstimateTokens(cleanedUserText),
                    OutputTokenCount = 24,
                    TotalTokenCount = EstimateTokens(cleanedUserText) + 24
                }
            };
        }

        // Step 2: after inspecting invoice status, attempt refund if user asked for one
        if (calledToolNames.Contains(AgentToolCatalog.GetInvoiceStatus) &&
            wantsRefund &&
            invoiceMatch.Success &&
            !calledToolNames.Contains(AgentToolCatalog.IssueRefund))
        {
            var amount = ExtractRefundAmount(cleanedUserText, toolResults);
            var calls = new List<AIContent>
            {
                new FunctionCallContent(
                    callId: "demo-call-refund",
                    name: AgentToolCatalog.IssueRefund,
                    arguments: new Dictionary<string, object?>
                    {
                        ["invoiceId"] = invoiceMatch.Value.ToUpperInvariant(),
                        ["amountUsd"] = amount,
                        ["reason"] = cleanedUserText
                    })
            };

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, calls))
            {
                ModelId = _modelId,
                Usage = new UsageDetails
                {
                    InputTokenCount = EstimateTokens(cleanedUserText) + 40,
                    OutputTokenCount = 24,
                    TotalTokenCount = EstimateTokens(cleanedUserText) + 64
                }
            };
        }

        // Step 3: synthesize final response from deterministic tool results
        var sb = new StringBuilder();
        sb.AppendLine("[Demo Agent Mode] Summary of verified tool actions:");
        foreach (var result in toolResults)
        {
            var resultStr = result.Result?.ToString() ?? string.Empty;
            sb.AppendLine($"- {CompactExcerpt(resultStr, 260)}");
        }

        var finalReply = sb.ToString().Trim();
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, finalReply))
        {
            ModelId = _modelId,
            Usage = new UsageDetails
            {
                InputTokenCount = EstimateTokens(cleanedUserText) + 80,
                OutputTokenCount = EstimateTokens(finalReply),
                TotalTokenCount = EstimateTokens(cleanedUserText) + 80 + EstimateTokens(finalReply)
            }
        };
    }

    private static decimal ExtractRefundAmount(string userText, IList<FunctionResultContent> toolResults)
    {
        // Prefer explicit dollar amount in user text (e.g., $1,200 or $250.50).
        var dollarMatch = DollarAmountRegex().Match(userText);
        if (dollarMatch.Success &&
            decimal.TryParse(dollarMatch.Groups[1].Value.Replace(",", string.Empty), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) &&
            parsed > 0m)
        {
            return parsed;
        }

        // Fall back to remaining invoice amount from get_invoice_status JSON payload.
        foreach (var result in toolResults)
        {
            var raw = result.Result?.ToString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("amountUsd", out var amountEl) &&
                    amountEl.TryGetDecimal(out var invoiceAmount) &&
                    invoiceAmount > 0m)
                {
                    var refunded = doc.RootElement.TryGetProperty("refundedAmountUsd", out var refEl) && refEl.TryGetDecimal(out var r)
                        ? r
                        : 0m;
                    return Math.Max(0m, invoiceAmount - refunded);
                }
            }
            catch (JsonException)
            {
            }
        }

        return 0m;
    }

    private static long EstimateTokens(string text) =>
        Math.Max(1, (long)Math.Ceiling(text.Length / 4.0));

    [GeneratedRegex(@"<source\s+index=""(?<index>\d+)""\s+title=""(?<title>[^""]*)""[^>]*>\s*(?<body>[\s\S]*?)\s*</source>", RegexOptions.IgnoreCase)]
    private static partial Regex SourceBlockRegex();

    [GeneratedRegex(@"\bINV-\d+\b", RegexOptions.IgnoreCase)]
    private static partial Regex InvoiceIdRegex();

    [GeneratedRegex(@"\bkey-[a-z0-9-]+\b", RegexOptions.IgnoreCase)]
    private static partial Regex ApiKeyIdRegex();

    [GeneratedRegex(@"\$\s*([\d,]+(?:\.\d{1,2})?)")]
    private static partial Regex DollarAmountRegex();

    [GeneratedRegex(@"(?<![\d,$€£])\b500\b")]
    private static partial Regex Http500Regex();
}
