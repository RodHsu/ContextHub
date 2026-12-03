using System.Data;
using System.Linq.Expressions;
using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Memory.Infrastructure;

public sealed partial class MemoryDbContext
{
    public async Task<TopologyImpactCoverageSnapshot?> ReadTopologyImpactCoverageAsync(
        TopologyImpactCoverageRequest request, Guid tenantId, Guid ownerUserId,
        int maxProjects, int maxEdges, int maxRules, CancellationToken cancellationToken)
    {
        if (Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new TopologyImpactPreviewUnavailableException();
        ValidateCoverageBounds(maxProjects, maxEdges, maxRules);

        try
        {
            await using var transaction = await Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            await Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
            await Database.ExecuteSqlRawAsync("SET LOCAL statement_timeout = '2s'", cancellationToken);

            return await ReadCoverageSnapshotAsync(request, tenantId, ownerUserId, maxProjects, maxEdges, maxRules, cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TopologyImpactPreviewUnavailableException();
        }
    }

    public async Task<TopologyImpactCoverageSnapshot?> ReadTopologyImpactCoverageForApplyAsync(
        TopologyImpactCoverageRequest request, Guid tenantId, Guid ownerUserId,
        int maxProjects, int maxEdges, int maxRules, CancellationToken cancellationToken)
    {
        if (!Database.IsNpgsql() || System.Transactions.Transaction.Current is not null ||
            Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
            throw new TopologyImpactPreviewUnavailableException();
        ValidateCoverageBounds(maxProjects, maxEdges, maxRules);

        try
        {
            await Database.ExecuteSqlRawAsync("SET LOCAL statement_timeout = '2s'", cancellationToken);
            // Read Committed takes each statement's snapshot after the shared writer lock is granted.
            // The caller retains the transaction and lock while validating and applying the change.
            await AcquireTransactionLockAsync(PlatformFoundationStore.AuthorizationWriteLockKey, cancellationToken);
            return await ReadCoverageSnapshotAsync(request, tenantId, ownerUserId, maxProjects, maxEdges, maxRules, cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TopologyImpactPreviewUnavailableException();
        }
    }

    private static void ValidateCoverageBounds(int maxProjects, int maxEdges, int maxRules)
    {
        if (maxProjects <= 0 || maxEdges is <= 0 or int.MaxValue || maxRules is <= 0 or int.MaxValue)
            throw new TopologyImpactPreviewUnavailableException();
    }

    private async Task<TopologyImpactCoverageSnapshot?> ReadCoverageSnapshotAsync(
        TopologyImpactCoverageRequest request, Guid tenantId, Guid ownerUserId,
        int maxProjects, int maxEdges, int maxRules, CancellationToken cancellationToken)
    {
        var parentKey = ProjectContext.IdentityKey(request.ParentProjectId);
        var childKey = ProjectContext.IdentityKey(request.ChildProjectId);
        var targets = await OwnedInheritableTopologyEdges(tenantId, ownerUserId)
            .Where(edge => edge.Dimension == request.Dimension &&
                ProjectContext.IdentityKey(edge.ParentProjectId) == parentKey &&
                ProjectContext.IdentityKey(edge.ChildProjectId) == childKey)
            .Select(edge => new { edge.Id, edge.Revision })
            .Take(2).ToArrayAsync(cancellationToken);
        if (targets.Length == 0)
            return null;
        if (targets.Length != 1 || targets[0].Id == Guid.Empty || targets[0].Revision <= 0)
            throw new TopologyImpactPreviewUnavailableException();
        if (targets[0].Revision != request.ExpectedRevision)
            throw new SafeEditConflictException(SafeEditConflictCodes.StaleReadVersion, null);

        var tenantEdges = ProjectHierarchies.AsNoTracking()
            .Where(edge => edge.TenantId == tenantId && edge.AuthorizationInheritable);
        var projects = new HashSet<string>(StringComparer.Ordinal) { childKey };
        // All outgoing edges are reached again through the incoming pass, which adds alternate ancestors.
        await ReadCoverageEdgesAsync(tenantEdges, projects, followParents: false, maxProjects, maxEdges, cancellationToken);
        var edges = await ReadCoverageEdgesAsync(tenantEdges, projects, followParents: true, maxProjects, maxEdges, cancellationToken);
        if (!edges.Any(edge => edge.Id == targets[0].Id))
            throw new TopologyImpactPreviewUnavailableException();

        var projectKeys = projects.ToArray();
        var rules = await ReadCoverageRulesAsync(tenantId, projectKeys, maxRules, cancellationToken);
        var versions = await ReadCoverageVersionsAsync(tenantId, projectKeys, maxRules, cancellationToken);
        return new(targets[0].Id, edges, rules) { Versions = versions };
    }

    private async Task<IReadOnlyList<TopologyImpactCoverageVersion>> ReadCoverageVersionsAsync(
        Guid tenantId, string[] projectKeys, int maxVersions, CancellationToken cancellationToken)
    {
        var versions = await ProjectSecurityRevisions.AsNoTracking()
            .Where(row => row.TenantId == tenantId && projectKeys.Contains(ProjectContext.IdentityKey(row.ProjectId)))
            .Select(row => new TopologyImpactCoverageVersion(row.Id, row.OwnerUserId,
                row.ProjectId.Substring(0, 201), row.TopologyRevision, row.PolicyRevision, row.GrantRevision))
            .Take(maxVersions + 1).ToArrayAsync(cancellationToken);
        if (versions.Length > maxVersions || versions.Any(row => row.Id == Guid.Empty || row.OwnerUserId == Guid.Empty ||
            !IsCoverageText(row.ProjectId, 200) || row.Topology < 0 || row.Policy < 0 || row.Grant < 0))
            throw new TopologyImpactPreviewUnavailableException();
        return versions;
    }

    private static readonly Expression<Func<ProjectHierarchy, TopologyImpactCoverageEdge>> CoverageEdgeProjection =
        edge => new TopologyImpactCoverageEdge(edge.Id, edge.OwnerUserId,
            new AuthorizationTopologyEdge(edge.ParentProjectId.Substring(0, 201), edge.ChildProjectId.Substring(0, 201),
                edge.Dimension.Substring(0, 101), true, edge.Revision));

    private static async Task<IReadOnlyList<TopologyImpactCoverageEdge>> ReadCoverageEdgesAsync(
        IQueryable<ProjectHierarchy> edgeQuery, HashSet<string> projects,
        bool followParents, int maxProjects, int maxEdges, CancellationToken cancellationToken)
    {
        var frontier = projects.ToArray();
        var edges = new List<TopologyImpactCoverageEdge>();
        while (frontier.Length > 0)
        {
            var nextFrontier = frontier;
            var candidates = followParents
                ? edgeQuery.Where(edge => nextFrontier.Contains(ProjectContext.IdentityKey(edge.ChildProjectId)))
                : edgeQuery.Where(edge => nextFrontier.Contains(ProjectContext.IdentityKey(edge.ParentProjectId)));
            var next = await candidates.Select(CoverageEdgeProjection)
                .Take(maxEdges - edges.Count + 1).ToArrayAsync(cancellationToken);
            if (next.Length > maxEdges - edges.Count || next.Any(candidate =>
                candidate.Id == Guid.Empty || candidate.Edge.Revision <= 0 ||
                !IsCoverageText(candidate.Edge.ParentProjectId, 200) || !IsCoverageText(candidate.Edge.ChildProjectId, 200) ||
                !IsCoverageText(candidate.Edge.Dimension, 100)))
                throw new TopologyImpactPreviewUnavailableException();

            edges.AddRange(next);
            frontier = next.Select(candidate => ProjectContext.IdentityKey(
                    followParents ? candidate.Edge.ParentProjectId : candidate.Edge.ChildProjectId))
                .Where(projects.Add).ToArray();
            if (projects.Count > maxProjects)
                throw new TopologyImpactPreviewUnavailableException();
        }

        return edges;
    }

    private async Task<IReadOnlyList<TopologyImpactCoverageRule>> ReadCoverageRulesAsync(
        Guid tenantId, string[] projects, int maxRules, CancellationToken cancellationToken)
    {
        var policies = await ProjectAuthorizationPolicies.AsNoTracking()
            .Where(rule => rule.TenantId == tenantId && rule.ResourceType == null && rule.ResourceId == null &&
                projects.Contains(ProjectContext.IdentityKey(rule.ProjectId)))
            .Select(rule => new TopologyImpactCoverageRule(rule.OwnerUserId,
                new AuthorizationRule(rule.ProjectId.Substring(0, 201), rule.PrincipalId.Substring(0, 301),
                    rule.Right.Substring(0, 201), rule.Effect, AuthorizationRuleSource.PolicyDerived, string.Empty)))
            .Take(maxRules + 1).ToArrayAsync(cancellationToken);
        if (policies.Length > maxRules)
            throw new TopologyImpactPreviewUnavailableException();

        var grants = await ProjectExplicitGrants.AsNoTracking()
            .Where(rule => rule.TenantId == tenantId && rule.ResourceType == null && rule.ResourceId == null &&
                projects.Contains(ProjectContext.IdentityKey(rule.ProjectId)))
            .Select(rule => new TopologyImpactCoverageRule(rule.OwnerUserId,
                new AuthorizationRule(rule.ProjectId.Substring(0, 201), rule.PrincipalId.Substring(0, 301),
                    rule.Right.Substring(0, 201), rule.Effect, AuthorizationRuleSource.ExplicitGrant, string.Empty)))
            .Take(maxRules - policies.Length + 1).ToArrayAsync(cancellationToken);
        if (grants.Length > maxRules - policies.Length)
            throw new TopologyImpactPreviewUnavailableException();

        TopologyImpactCoverageRule[] rules = [.. policies, .. grants];
        if (rules.Any(candidate => !IsCoverageText(candidate.Rule.ProjectId, 200) ||
            !IsCoverageText(candidate.Rule.PrincipalId, 300) || !IsCoverageText(candidate.Rule.Right, 200) ||
            candidate.Rule.Effect is not (AuthorizationEffect.Allow or AuthorizationEffect.Deny)))
            throw new TopologyImpactPreviewUnavailableException();
        return rules;
    }

    private static bool IsCoverageText(string value, int maxLength)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength;
}
