using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Services;
using TenantCopilot.McpServer;

namespace TenantCopilot.Tests;

public sealed class McpServerIntegrationTests
{
    private static async Task<McpTestSession> StartSessionAsync(
        string tenantId,
        string userId,
        string rolesCsv,
        bool seedSampleKb = true)
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["McpTenant:TenantId"] = tenantId,
            ["McpTenant:UserId"] = userId,
            ["McpTenant:SeedSampleKnowledgeBase"] = seedSampleKb ? "true" : "false"
        });

        var roles = rolesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < roles.Length; i++)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"McpTenant:Roles:{i}"] = roles[i]
            });
        }

        // Clear env overrides during isolated tests so in-memory config governs identity deterministically.
        Environment.SetEnvironmentVariable(McpTenantOptions.TenantIdEnvVar, null);
        Environment.SetEnvironmentVariable(McpTenantOptions.UserIdEnvVar, null);
        Environment.SetEnvironmentVariable(McpTenantOptions.RolesEnvVar, null);

        McpServerBootstrap.ConfigureCoreServices(builder.Services, builder.Configuration);
        McpServerBootstrap.AddTenantCopilotMcpServer(builder.Services)
            .WithStreamServerTransport(
                inputStream: clientToServer.Reader.AsStream(),
                outputStream: serverToClient.Writer.AsStream());

        var host = builder.Build();

        if (seedSampleKb)
        {
            using var scope = host.Services.CreateScope();
            var rag = scope.ServiceProvider.GetRequiredService<RagService>();
            var accessor = scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>();
            await SampleKnowledgeBaseSeeder.SeedAsync(rag, accessor);
        }

        await host.StartAsync();

        var clientTransport = new StreamClientTransport(
            serverInput: clientToServer.Writer.AsStream(),
            serverOutput: serverToClient.Reader.AsStream());

        var client = await McpClient.CreateAsync(clientTransport);
        return new McpTestSession(host, client, clientToServer, serverToClient);
    }

    [Fact]
    public async Task McpProtocol_DiscoversAllToolsResourcesAndPrompts_WithoutExposingTenantId()
    {
        await using var session = await StartSessionAsync("acme-corp", "analyst-1", "finance");

        var tools = await session.Client.ListToolsAsync();
        var toolNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("search_knowledge_base", toolNames);
        Assert.Contains("query_knowledge_base", toolNames);
        Assert.Contains("get_invoice_status", toolNames);
        Assert.Contains("request_refund", toolNames);
        Assert.Contains("request_api_key_revocation", toolNames);
        Assert.Contains("list_pending_approvals", toolNames);
        Assert.Contains("decide_approval", toolNames);
        Assert.Contains("get_tenant_usage", toolNames);
        Assert.Equal(8, toolNames.Count);

        // Security invariant: tenantId and userRoles must NEVER appear as tool arguments.
        foreach (var tool in tools)
        {
            var schemaJson = tool.JsonSchema.GetRawText();
            Assert.DoesNotContain("\"tenantId\"", schemaJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"userRoles\"", schemaJson, StringComparison.OrdinalIgnoreCase);
        }

        var resources = await session.Client.ListResourcesAsync();
        var uris = resources.Select(r => r.Uri).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("tenantcopilot://tenant/profile", uris);
        Assert.Contains("tenantcopilot://tenant/documents", uris);
        Assert.Contains("tenantcopilot://tenant/approvals/pending", uris);

        var prompts = await session.Client.ListPromptsAsync();
        var promptNames = prompts.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("triage_support_ticket", promptNames);
        Assert.Contains("investigate_refund_request", promptNames);
    }

    [Fact]
    public async Task McpProtocol_EnforcesRbacAndTenantIsolationAcrossToolsAndResources()
    {
        // 1. acme-corp regular "user" role sees public runbook, NOT finance doc, and cannot refund.
        await using (var userSession = await StartSessionAsync("acme-corp", "rep-1", "user"))
        {
            var publicSearch = await CallToolJsonAsync(userSession.Client, "search_knowledge_base", new Dictionary<string, object?>
            {
                ["query"] = "ERR_QUOTA_429"
            });
            Assert.True(publicSearch.GetProperty("totalHits").GetInt32() >= 1);

            var financeSearch = await CallToolJsonAsync(userSession.Client, "search_knowledge_base", new Dictionary<string, object?>
            {
                ["query"] = "INV-4421 refund approval"
            });
            Assert.Equal(0, financeSearch.GetProperty("totalHits").GetInt32());

            var refundAttempt = await CallToolJsonAsync(userSession.Client, "request_refund", new Dictionary<string, object?>
            {
                ["invoiceId"] = "INV-4421",
                ["amountUsd"] = 1200,
                ["reason"] = "Unauthorized test"
            });
            Assert.Equal("blocked_by_policy", refundAttempt.GetProperty("status").GetString());

            var docsText = await ReadResourceTextAsync(userSession.Client, "tenantcopilot://tenant/documents");
            Assert.Contains("runbook-quota", docsText);
            Assert.DoesNotContain("finance-refund-policy", docsText);
        }

        // 2. beta-inc admin/finance CANNOT see acme-corp invoices or docs.
        await using (var betaSession = await StartSessionAsync("beta-inc", "beta-admin", "admin,finance"))
        {
            var inv = await CallToolJsonAsync(betaSession.Client, "get_invoice_status", new Dictionary<string, object?>
            {
                ["invoiceId"] = "INV-4421"
            });
            Assert.Equal("not_found", inv.GetProperty("status").GetString());

            var search = await CallToolJsonAsync(betaSession.Client, "search_knowledge_base", new Dictionary<string, object?>
            {
                ["query"] = "ERR_QUOTA_429"
            });
            Assert.Equal(0, search.GetProperty("totalHits").GetInt32());
        }
    }

    [Fact]
    public async Task McpProtocol_HitlRefundLifecycle_PauseReadResourceApproveAndBlockReplay()
    {
        await using var session = await StartSessionAsync("acme-corp", "cfo-1", "finance");

        // Request high-value refund -> pauses for HITL approval
        var requestRefund = await CallToolJsonAsync(session.Client, "request_refund", new Dictionary<string, object?>
        {
            ["invoiceId"] = "INV-4421",
            ["amountUsd"] = 1200,
            ["reason"] = "Duplicate billing"
        });
        Assert.Equal("pending_human_approval", requestRefund.GetProperty("status").GetString());
        var approvalId = requestRefund.GetProperty("approvalId").GetString()!;

        // Read pending approvals MCP resource
        var pendingResource = await ReadResourceTextAsync(session.Client, "tenantcopilot://tenant/approvals/pending");
        Assert.Contains(approvalId, pendingResource);

        // Approve via MCP tool
        var approveResult = await CallToolJsonAsync(session.Client, "decide_approval", new Dictionary<string, object?>
        {
            ["approvalId"] = approvalId,
            ["decision"] = "approve",
            ["comment"] = "Verified duplicate charge"
        });
        Assert.Equal("approved", approveResult.GetProperty("status").GetString());

        // Invoice is now Refunded
        var invoiceJson = await CallToolJsonAsync(session.Client, "get_invoice_status", new Dictionary<string, object?>
        {
            ["invoiceId"] = "INV-4421"
        });
        Assert.Equal("Refunded", invoiceJson.GetProperty("invoice").GetProperty("status").GetString());
        Assert.Equal(1200m, invoiceJson.GetProperty("invoice").GetProperty("refundedAmountUsd").GetDecimal());

        // Replay approve returns conflict
        var replay = await CallToolJsonAsync(session.Client, "decide_approval", new Dictionary<string, object?>
        {
            ["approvalId"] = approvalId,
            ["decision"] = "approve"
        });
        Assert.Equal("conflict", replay.GetProperty("status").GetString());
    }

    [Fact]
    public async Task McpProtocol_ReadsTenantProfileResourceAndPromptTemplate()
    {
        await using var session = await StartSessionAsync("acme-corp", "sec-1", "security");

        var profileText = await ReadResourceTextAsync(session.Client, "tenantcopilot://tenant/profile");
        using var profileDoc = JsonDocument.Parse(profileText);
        Assert.Equal("acme-corp", profileDoc.RootElement.GetProperty("tenantId").GetString());
        Assert.Equal("sec-1", profileDoc.RootElement.GetProperty("userId").GetString());
        Assert.Equal(500m, profileDoc.RootElement.GetProperty("hitlRefundThresholdUsd").GetDecimal());

        var prompt = await session.Client.GetPromptAsync(
            "investigate_refund_request",
            new Dictionary<string, object?>
            {
                ["invoiceId"] = "INV-4421",
                ["customerReason"] = "Charged twice on monthly cycle"
            });

        var combined = string.Join('\n', prompt.Messages.Select(m => m.Content is TextContentBlock tb ? tb.Text : string.Empty));
        Assert.Contains("INV-4421", combined);
        Assert.Contains("pending_human_approval", combined);
    }

    private static async Task<JsonElement> CallToolJsonAsync(
        McpClient client,
        string toolName,
        IReadOnlyDictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(toolName, args);
        var text = result.Content.OfType<TextContentBlock>().First().Text;
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static async Task<string> ReadResourceTextAsync(McpClient client, string uri)
    {
        var result = await client.ReadResourceAsync(uri);
        return result.Contents.OfType<TextResourceContents>().First().Text;
    }

    private sealed class McpTestSession : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly Pipe _clientToServer;
        private readonly Pipe _serverToClient;

        public McpClient Client { get; }

        public McpTestSession(IHost host, McpClient client, Pipe clientToServer, Pipe serverToClient)
        {
            _host = host;
            Client = client;
            _clientToServer = clientToServer;
            _serverToClient = serverToClient;
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _clientToServer.Writer.CompleteAsync();
            await _serverToClient.Writer.CompleteAsync();
            await _host.StopAsync(TimeSpan.FromSeconds(3));
            _host.Dispose();
        }
    }
}
