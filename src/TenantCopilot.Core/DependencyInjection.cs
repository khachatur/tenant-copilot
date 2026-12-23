using System.ClientModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OllamaSharp;
using OpenAI;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Services;
using FailoverChatClient = TenantCopilot.Core.Middleware.FailoverChatClient;

namespace TenantCopilot.Core;

public static class DependencyInjection
{
    public const string DefaultGeminiEndpoint = "https://generativelanguage.googleapis.com/v1beta/openai/";
    public const string DefaultOllamaEndpoint = "http://localhost:11434";

    public static IServiceCollection AddTenantCopilotAi(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AiProviderOptions>(configuration.GetSection(AiProviderOptions.SectionName));
        services.AddSingleton<ITenantContextAccessor, TenantContextAccessor>();
        services.AddSingleton<IUsageTracker, InMemoryUsageTracker>();

        services.AddSingleton<IChatClient>(sp =>
        {
            var aiOptions = sp.GetRequiredService<IOptions<AiProviderOptions>>();
            var config = aiOptions.Value;
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var tenantAccessor = sp.GetRequiredService<ITenantContextAccessor>();
            var usageTracker = sp.GetRequiredService<IUsageTracker>();

            var primaryClient = CreateProviderClient(config.Primary);
            IChatClient? fallbackClient = config.Fallback is not null && !string.IsNullOrWhiteSpace(config.Fallback.Provider)
                ? CreateProviderClient(config.Fallback)
                : null;

            var timeout = TimeSpan.FromSeconds(Math.Clamp(config.TimeoutSeconds, 1, 300));

            return new ChatClientBuilder(primaryClient)
                .Use(inner => new FailoverChatClient(
                    inner,
                    fallbackClient,
                    config.Primary.Provider,
                    config.Fallback?.Provider,
                    timeout,
                    loggerFactory.CreateLogger<FailoverChatClient>()))
                .Use(inner => new UsageMeteringChatClient(
                    inner,
                    tenantAccessor,
                    usageTracker,
                    aiOptions,
                    loggerFactory.CreateLogger<UsageMeteringChatClient>()))
                .UseLogging(loggerFactory)
                .Build(sp);
        });

        services.AddScoped<TriageService>();
        services.AddScoped<ChatStreamService>();

        return services;
    }

    public static IChatClient CreateProviderClient(ProviderConfig config)
    {
        var provider = config.Provider?.Trim() ?? "Mock";

        return provider.ToLowerInvariant() switch
        {
            "mock" or "demo" => new DemoChatClient(string.IsNullOrWhiteSpace(config.Model) ? "demo-local-v1" : config.Model),
            "ollama" => new OllamaApiClient(
                new Uri(string.IsNullOrWhiteSpace(config.Endpoint) ? DefaultOllamaEndpoint : config.Endpoint),
                string.IsNullOrWhiteSpace(config.Model) ? "llama3.2" : config.Model),
            "gemini" => CreateOpenAiCompatibleClient(
                config,
                defaultEndpoint: DefaultGeminiEndpoint,
                defaultModel: "gemini-2.5-flash"),
            "openai" => CreateOpenAiCompatibleClient(
                config,
                defaultEndpoint: null,
                defaultModel: "gpt-4o-mini"),
            _ => throw new InvalidOperationException(
                $"Unsupported AI provider '{config.Provider}'. Supported values: Mock, Gemini, OpenAI, Ollama.")
        };
    }

    private static IChatClient CreateOpenAiCompatibleClient(
        ProviderConfig config,
        string? defaultEndpoint,
        string defaultModel)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKey))
        {
            throw new InvalidOperationException(
                $"API key is required for AI provider '{config.Provider}'. Set it via dotnet user-secrets or environment variables (Ai:Primary:ApiKey).");
        }

        var model = string.IsNullOrWhiteSpace(config.Model) ? defaultModel : config.Model;
        var endpoint = string.IsNullOrWhiteSpace(config.Endpoint) ? defaultEndpoint : config.Endpoint;

        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            var clientOptions = new OpenAIClientOptions { Endpoint = new Uri(endpoint) };
            return new OpenAIClient(new ApiKeyCredential(config.ApiKey), clientOptions)
                .GetChatClient(model)
                .AsIChatClient();
        }

        return new OpenAIClient(new ApiKeyCredential(config.ApiKey))
            .GetChatClient(model)
            .AsIChatClient();
    }
}
