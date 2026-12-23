using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Services;
using TenantCopilot.McpServer;

var builder = Host.CreateApplicationBuilder(args);

// CRITICAL for MCP stdio transport: route ALL logs strictly to stderr so stdout
// remains clean JSON-RPC framing.
builder.Logging.AddConsole(consoleLogOptions =>
{
    consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
});

McpServerBootstrap.ConfigureCoreServices(builder.Services, builder.Configuration);
McpServerBootstrap.AddTenantCopilotMcpServer(builder.Services)
    .WithStdioServerTransport();

var host = builder.Build();

var tenantOptions = host.Services
    .GetRequiredService<Microsoft.Extensions.Options.IOptions<McpTenantOptions>>()
    .Value;

if (tenantOptions.SeedSampleKnowledgeBase)
{
    using var scope = host.Services.CreateScope();
    var ragService = scope.ServiceProvider.GetRequiredService<RagService>();
    var accessor = scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>();
    await SampleKnowledgeBaseSeeder.SeedAsync(ragService, accessor);
}

await host.RunAsync();
