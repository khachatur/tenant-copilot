using Microsoft.Extensions.Options;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Rag;

namespace TenantCopilot.McpServer;

public sealed class McpTenantOptions
{
    public const string SectionName = "McpTenant";

    public const string TenantIdEnvVar = "TENANTCOPILOT_TENANT_ID";
    public const string UserIdEnvVar = "TENANTCOPILOT_USER_ID";
    public const string RolesEnvVar = "TENANTCOPILOT_USER_ROLES";

    public string TenantId { get; set; } = "acme-corp";

    public string UserId { get; set; } = "mcp-operator";

    public string[] Roles { get; set; } = ["user"];

    public bool SeedSampleKnowledgeBase { get; set; } = true;
}

/// <summary>
/// Pins server-side tenant and RBAC identity into <see cref="ITenantContextAccessor"/>
/// for every MCP tool/resource call so LLM arguments can never spoof TenantId or Roles.
/// </summary>
public sealed class McpTenantContextScope
{
    private readonly ITenantContextAccessor _accessor;
    private readonly IOptions<McpTenantOptions> _options;

    public McpTenantContextScope(
        ITenantContextAccessor accessor,
        IOptions<McpTenantOptions> options)
    {
        _accessor = accessor;
        _options = options;
    }

    public TenantContext CurrentIdentity
    {
        get
        {
            var opts = _options.Value;
            var tenantId = string.IsNullOrWhiteSpace(opts.TenantId) ? "acme-corp" : opts.TenantId.Trim();
            var userId = string.IsNullOrWhiteSpace(opts.UserId) ? "mcp-operator" : opts.UserId.Trim();
            var roles = RbacPolicy.NormalizeRoles(opts.Roles);
            return new TenantContext(tenantId, userId, roles);
        }
    }

    public T Execute<T>(Func<TenantContext, T> action)
    {
        var previous = _accessor.Current;
        var identity = CurrentIdentity;
        _accessor.Current = identity;
        try
        {
            return action(identity);
        }
        finally
        {
            _accessor.Current = previous;
        }
    }

    public async Task<T> ExecuteAsync<T>(Func<TenantContext, Task<T>> action)
    {
        var previous = _accessor.Current;
        var identity = CurrentIdentity;
        _accessor.Current = identity;
        try
        {
            return await action(identity);
        }
        finally
        {
            _accessor.Current = previous;
        }
    }
}
