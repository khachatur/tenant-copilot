using TenantCopilot.Core.Models;

namespace TenantCopilot.Core.Rag;

public interface IVectorStore
{
    string ProviderName { get; }

    Task EnsureCollectionAsync(CancellationToken cancellationToken = default);

    Task UpsertAsync(IReadOnlyList<DocumentChunkRecord> chunks, CancellationToken cancellationToken = default);

    Task DeleteDocumentAsync(string tenantId, string documentId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ScoredChunk>> SearchDenseAsync(
        ReadOnlyMemory<float> queryVector,
        RetrievalFilter filter,
        int topK,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ScoredChunk>> SearchLexicalAsync(
        string query,
        RetrievalFilter filter,
        int topK,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DocumentSummary>> ListDocumentsAsync(
        string tenantId,
        IReadOnlyCollection<string> userRoles,
        CancellationToken cancellationToken = default);

    Task<DocumentAccessInfo?> GetDocumentAccessInfoAsync(
        string tenantId,
        string documentId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Centralized fail-closed multi-tenant and RBAC authorization rules shared by all vector stores.
/// </summary>
public static class RbacPolicy
{
    public const string WildcardRole = "*";

    public static string NormalizeRole(string role) =>
        role.Trim().ToLowerInvariant();

    public static IReadOnlyList<string> NormalizeRoles(IEnumerable<string>? roles)
    {
        if (roles is null)
        {
            return [];
        }

        return roles
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(NormalizeRole)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Fail-closed check: returns false if either the chunk ACL or caller roles are empty.
    /// Grants access when chunkAllowedRoles contains "*" or intersects userRoles (case-insensitive).
    /// </summary>
    public static bool IsAuthorized(
        IReadOnlyCollection<string> chunkAllowedRoles,
        IReadOnlyCollection<string> userRoles)
    {
        if (chunkAllowedRoles.Count == 0 || userRoles.Count == 0)
        {
            return false;
        }

        var normalizedUserRoles = NormalizeRoles(userRoles);
        if (normalizedUserRoles.Count == 0)
        {
            return false;
        }

        var userRoleSet = new HashSet<string>(normalizedUserRoles, StringComparer.Ordinal);
        foreach (var allowed in chunkAllowedRoles)
        {
            if (string.IsNullOrWhiteSpace(allowed))
            {
                continue;
            }

            var normalizedAllowed = NormalizeRole(allowed);
            if (normalizedAllowed == WildcardRole || userRoleSet.Contains(normalizedAllowed))
            {
                return true;
            }
        }

        return false;
    }

    public static void ValidateTenantId(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("TenantId is required for vector store operations.", nameof(tenantId));
        }
    }
}
