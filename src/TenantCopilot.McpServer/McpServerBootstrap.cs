using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using TenantCopilot.Core;
using TenantCopilot.McpServer.Prompts;
using TenantCopilot.McpServer.Resources;
using TenantCopilot.McpServer.Tools;

namespace TenantCopilot.McpServer;

public static class McpServerBootstrap
{
    public static IServiceCollection ConfigureCoreServices(
        IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddTenantCopilotAi(configuration);
        services.AddTenantCopilotRag(configuration);
        services.AddTenantCopilotAgents(configuration);

        services.Configure<McpTenantOptions>(opts =>
        {
            configuration.GetSection(McpTenantOptions.SectionName).Bind(opts);

            var envTenant = Environment.GetEnvironmentVariable(McpTenantOptions.TenantIdEnvVar);
            if (!string.IsNullOrWhiteSpace(envTenant))
            {
                opts.TenantId = envTenant.Trim();
            }

            var envUser = Environment.GetEnvironmentVariable(McpTenantOptions.UserIdEnvVar);
            if (!string.IsNullOrWhiteSpace(envUser))
            {
                opts.UserId = envUser.Trim();
            }

            var envRoles = Environment.GetEnvironmentVariable(McpTenantOptions.RolesEnvVar);
            if (!string.IsNullOrWhiteSpace(envRoles))
            {
                opts.Roles = envRoles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
        });

        services.AddSingleton<McpTenantContextScope>();
        return services;
    }

    public static IMcpServerBuilder AddTenantCopilotMcpServer(IServiceCollection services) =>
        services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new()
                {
                    Name = "TenantCopilot.McpServer",
                    Version = "1.0.0"
                };
            })
            .WithToolsFromAssembly(typeof(TenantCopilotMcpTools).Assembly)
            .WithResourcesFromAssembly(typeof(TenantCopilotMcpResources).Assembly)
            .WithPromptsFromAssembly(typeof(TenantCopilotMcpPrompts).Assembly);
}
