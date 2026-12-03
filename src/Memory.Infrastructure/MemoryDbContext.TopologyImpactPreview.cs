using System.Data;
using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Memory.Infrastructure;

public sealed partial class MemoryDbContext
{
    public Task<long?> ReadTopologyEdgeRevisionAsync(
        TopologyEdgeRevisionRequest request, Guid tenantId, Guid ownerUserId, CancellationToken cancellationToken)
        => ReadExactTopologyRevisionAsync(OwnedInheritableTopologyEdges(tenantId, ownerUserId),
            ProjectContext.IdentityKey(request.ParentProjectId), ProjectContext.IdentityKey(request.ChildProjectId),
            request.Dimension, cancellationToken);

    public async Task<IReadOnlyList<TopologyEdgeRevisionResult>> ReadTopologyPreviewEdgesAsync(
        TopologyPreviewEdgesQuery query, Guid tenantId, Guid ownerUserId,
        IReadOnlyList<string> readableParentKeys, CancellationToken cancellationToken)
    {
        var childKey = ProjectContext.IdentityKey(query.ChildProjectId);
        var excludedParents = ProjectContext.IdentityKeys([query.ChildProjectId, ProjectContext.DefaultProjectId,
            ProjectContext.SharedProjectId, ProjectContext.UserProjectId, ProjectContext.AllProjectIdsSentinel]);
        var edges = OwnedInheritableTopologyEdges(tenantId, ownerUserId)
            .Where(edge => ProjectContext.IdentityKey(edge.ChildProjectId) == childKey &&
                !excludedParents.Contains(ProjectContext.IdentityKey(edge.ParentProjectId)) &&
                edge.ParentProjectId.Length > 0 && edge.ParentProjectId.Length <= 200 &&
                edge.Dimension.Length > 0 && edge.Dimension.Length <= 100 && edge.Revision > 0);
        if (readableParentKeys.Count > 0)
        {
            var allowed = readableParentKeys.ToArray();
            edges = edges.Where(edge => allowed.Contains(ProjectContext.IdentityKey(edge.ParentProjectId)));
        }

        try
        {
            return await edges.OrderBy(edge => ProjectContext.IdentityKey(edge.ParentProjectId))
                .ThenBy(edge => edge.Dimension).ThenBy(edge => edge.Id)
                .Skip(query.Offset).Take(query.Limit + 1)
                .Select(edge => new TopologyEdgeRevisionResult(edge.ParentProjectId, edge.ChildProjectId, edge.Dimension, edge.Revision))
                .ToArrayAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TopologyImpactPreviewUnavailableException();
        }
    }

    public async Task<TopologyImpactAuthoritySnapshot?> ReadTopologyImpactAuthorityAsync(
        TopologyImpactPreviewRequest request, string principalId, Guid tenantId, Guid ownerUserId,
        int maxProjects, int maxEdges, int maxRules, CancellationToken cancellationToken)
    {
        // Use one owned, read-only snapshot for the target, its ancestors, and their project rules.
        if (Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new TopologyImpactPreviewUnavailableException();

        try
        {
            await using var transaction = await Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            await Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
            await Database.ExecuteSqlRawAsync("SET LOCAL statement_timeout = '2s'", cancellationToken);

            var edgeQuery = OwnedInheritableTopologyEdges(tenantId, ownerUserId);
            var parentKey = ProjectContext.IdentityKey(request.ParentProjectId);
            var childKey = ProjectContext.IdentityKey(request.ChildProjectId);
            var revision = await ReadExactTopologyRevisionAsync(edgeQuery, parentKey, childKey, request.Dimension, cancellationToken);
            if (revision is null) return null;
            if (revision != request.ExpectedRevision)
                throw new SafeEditConflictException(SafeEditConflictCodes.StaleReadVersion, null);

            var keys = new HashSet<string>(StringComparer.Ordinal) { childKey };
            string[] frontier = [childKey];
            var edges = new List<AuthorizationTopologyEdge>();
            while (frontier.Length > 0)
            {
                var next = await edgeQuery.Where(edge => frontier.Contains(ProjectContext.IdentityKey(edge.ChildProjectId)))
                    .Select(edge => new AuthorizationTopologyEdge(edge.ParentProjectId.Substring(0, 201),
                        edge.ChildProjectId.Substring(0, 201), edge.Dimension.Substring(0, 101), true, edge.Revision))
                    .Take(maxEdges - edges.Count + 1).ToArrayAsync(cancellationToken);
                if (next.Any(edge => edge.ParentProjectId.Length > 200 || edge.ChildProjectId.Length > 200 || edge.Dimension.Length > 100))
                    throw new TopologyImpactPreviewUnavailableException();
                edges.AddRange(next);
                frontier = next.Select(edge => ProjectContext.IdentityKey(edge.ParentProjectId)).Where(keys.Add).ToArray();
                if (edges.Count > maxEdges || keys.Count > maxProjects)
                    throw new TopologyImpactPreviewUnavailableException();
            }

            var projectKeys = keys.ToArray();
            var principalKey = ProjectContext.IdentityKey(principalId);
            var rightKeys = ProjectContext.IdentityKeys(request.Rights);
            var policies = await ProjectAuthorizationPolicies.AsNoTracking()
                .Where(rule => rule.TenantId == tenantId && rule.OwnerUserId == ownerUserId &&
                    rule.ResourceType == null && rule.ResourceId == null &&
                    (ProjectContext.IdentityKey(rule.PrincipalId) == principalKey || rule.PrincipalId == "*") &&
                    rightKeys.Contains(ProjectContext.IdentityKey(rule.Right)) &&
                    projectKeys.Contains(ProjectContext.IdentityKey(rule.ProjectId)))
                .Select(rule => new AuthorizationRule(rule.ProjectId, rule.PrincipalId, rule.Right, rule.Effect,
                    AuthorizationRuleSource.PolicyDerived, string.Empty, null, null))
                .Take(maxRules + 1).ToArrayAsync(cancellationToken);
            if (policies.Length > maxRules) throw new TopologyImpactPreviewUnavailableException();

            var grants = await ProjectExplicitGrants.AsNoTracking()
                .Where(rule => rule.TenantId == tenantId && rule.OwnerUserId == ownerUserId &&
                    rule.ResourceType == null && rule.ResourceId == null &&
                    (ProjectContext.IdentityKey(rule.PrincipalId) == principalKey || rule.PrincipalId == "*") &&
                    rightKeys.Contains(ProjectContext.IdentityKey(rule.Right)) &&
                    projectKeys.Contains(ProjectContext.IdentityKey(rule.ProjectId)))
                .Select(rule => new AuthorizationRule(rule.ProjectId, rule.PrincipalId, rule.Right, rule.Effect,
                    AuthorizationRuleSource.ExplicitGrant, string.Empty, null, null))
                .Take(maxRules - policies.Length + 1).ToArrayAsync(cancellationToken);
            if (policies.Length + grants.Length > maxRules) throw new TopologyImpactPreviewUnavailableException();

            return new(edges, [.. policies, .. grants]);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TopologyImpactPreviewUnavailableException();
        }
    }

    private IQueryable<ProjectHierarchy> OwnedInheritableTopologyEdges(Guid tenantId, Guid ownerUserId)
        => ProjectHierarchies.AsNoTracking()
            .Where(edge => edge.TenantId == tenantId && edge.OwnerUserId == ownerUserId && edge.AuthorizationInheritable);

    private static async Task<long?> ReadExactTopologyRevisionAsync(IQueryable<ProjectHierarchy> edges,
        string parentKey, string childKey, string dimension, CancellationToken cancellationToken)
    {
        long[] revisions;
        try
        {
            revisions = await edges.Where(edge => edge.Dimension == dimension &&
                    ProjectContext.IdentityKey(edge.ParentProjectId) == parentKey && ProjectContext.IdentityKey(edge.ChildProjectId) == childKey)
                .Select(edge => edge.Revision).Take(2).ToArrayAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TopologyImpactPreviewUnavailableException();
        }

        return revisions.Length switch
        {
            0 => null,
            1 => revisions[0],
            _ => throw new TopologyImpactPreviewUnavailableException()
        };
    }
}
