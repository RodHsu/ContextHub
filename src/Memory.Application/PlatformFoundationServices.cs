using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed record TopologyEdgeUpsertRequest(
    string ParentProjectId,
    string ChildProjectId,
    string Dimension,
    bool AuthorizationInheritable,
    long ExpectedRevision);

public sealed record AuthorizationRuleUpsertRequest(
    Guid? Id,
    string ProjectId,
    string PrincipalId,
    string Right,
    AuthorizationEffect Effect,
    string EvidenceRef,
    long ExpectedRevision,
    string? ResourceType = null,
    string? ResourceId = null);

public sealed record CanonicalTagSuggestionRequest(string ProjectId, string SuggestedName, string Rationale);

public interface IPlatformFoundationStore
{
    Task<AuthorizationTopologyEdge> UpsertTopologyEdgeAsync(TopologyEdgeUpsertRequest request, CancellationToken cancellationToken);
    Task<AuthorizationRule> UpsertPolicyAsync(AuthorizationRuleUpsertRequest request, CancellationToken cancellationToken);
    Task<AuthorizationRule> UpsertExplicitGrantAsync(AuthorizationRuleUpsertRequest request, CancellationToken cancellationToken);
    Task<EffectiveRightsResult> EvaluateAsync(string projectId, string principalId, IReadOnlyList<string> rights, string? resourceType, string? resourceId, CancellationToken cancellationToken);
    Task<TopologyEdgeRevisionResult?> ReadTopologyEdgeRevisionAsync(TopologyEdgeRevisionRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<TopologyPreviewEdgesPage> ListTopologyPreviewEdgesAsync(TopologyPreviewEdgesQuery query, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<TopologyImpactPreviewResult?> PreviewDisablingEdgeAsync(TopologyImpactPreviewRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<TopologyImpactCoverageResult?> PreviewTopologyImpactCoverageAsync(TopologyImpactCoverageRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<TopologyImpactApplyResult> ApplyTopologyEdgeDisableAsync(TopologyImpactApplyRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<CanonicalTagSuggestion> SuggestTagAsync(CanonicalTagSuggestionRequest request, CancellationToken cancellationToken);
}

public sealed class PlatformFoundationStore(
    IApplicationDbContext dbContext,
    IRequestActorAccessor actorAccessor,
    IClock clock,
    IEffectiveRightsEvaluator evaluator,
    ISecretProtector? topologyProofProtector = null) : IPlatformFoundationStore
{
    public const string AuthorizationWriteLockKey = "project-authorization-topology";
    private static readonly TimeSpan TopologyReadTimeout = TimeSpan.FromSeconds(3);

    public async Task<AuthorizationTopologyEdge> UpsertTopologyEdgeAsync(TopologyEdgeUpsertRequest request, CancellationToken cancellationToken)
    {
        var parent = ProjectContext.Normalize(request.ParentProjectId);
        var child = ProjectContext.Normalize(request.ChildProjectId);
        if (ProjectContext.Matches(parent, child)) throw new InvalidOperationException("A project cannot be its own parent.");
        if (ProjectContext.IsShared(parent) || ProjectContext.IsUser(parent) || ProjectContext.IsShared(child) || ProjectContext.IsUser(child)) throw new InvalidOperationException("Topology edges require regular projects.");
        var dimension = RequireText(request.Dimension, nameof(request.Dimension), 100);
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureProjectAllowed(actor, child, write: true);
        ActorAuthorization.EnsureProjectAllowed(actor, parent, write: false);

        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!transaction.OwnsTransaction)
        {
            throw new InvalidOperationException("Authorization topology updates require an owned transaction.");
        }
        // Owner and tenant-wide views can overlap, and a cycle can span multiple projects.
        await dbContext.AcquireTransactionLockAsync(AuthorizationWriteLockKey, cancellationToken);
        var scoped = Scope(dbContext.ProjectHierarchies, actor);
        var current = await scoped.AsNoTracking().Where(x => x.AuthorizationInheritable).Select(MapEdgeExpression).ToArrayAsync(cancellationToken);
        var entity = await scoped.SingleOrDefaultAsync(x => x.Dimension == dimension && Memory.Application.ProjectContext.Matches(x.ParentProjectId, parent) && Memory.Application.ProjectContext.Matches(x.ChildProjectId, child), cancellationToken);
        var currentRevision = entity?.Revision ?? 0;
        var previousInheritable = entity?.AuthorizationInheritable;
        if (currentRevision != request.ExpectedRevision) throw new DbUpdateConcurrencyException("Topology revision conflict; reload before retrying.");
        var replacement = new AuthorizationTopologyEdge(parent, child, dimension, request.AuthorizationInheritable, checked(currentRevision + 1));
        AuthorizationTopologyValidator.ValidateMutation(current, replacement, request.ExpectedRevision);
        var now = clock.UtcNow;
        if (entity is null)
        {
            entity = new ProjectHierarchy
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ParentProjectId = parent,
                ChildProjectId = child,
                Dimension = dimension,
                AuthorizationInheritable = request.AuthorizationInheritable,
                Revision = replacement.Revision,
                CreatedAt = now,
                UpdatedAt = now
            };
            await dbContext.ProjectHierarchies.AddAsync(entity, cancellationToken);
        }
        else
        {
            entity.AuthorizationInheritable = request.AuthorizationInheritable;
            entity.Revision = replacement.Revision;
            entity.UpdatedAt = now;
        }

        await StageTopologyMutationAsync(entity, currentRevision, previousInheritable, now, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        evaluator.InvalidateProjects(FindAuthorizationDescendants(child, current.Append(replacement)));
        return replacement;
    }

    private async Task<Guid> StageTopologyMutationAsync(
        ProjectHierarchy entity, long previousRevision, bool? previousInheritable, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await BumpRevisionAsync(entity.ChildProjectId, static revision => revision.TopologyRevision++, cancellationToken);
        var audit = new AuthorityOutboxEvent
        {
            TenantId = entity.TenantId,
            ProjectId = entity.ChildProjectId,
            Category = "Authorization",
            AggregateType = nameof(ProjectHierarchy),
            AggregateId = entity.Id.ToString("D"),
            EventType = previousInheritable.HasValue ? "Modified" : "Added",
            AuthorityRevision = entity.Revision,
            SecurityCritical = true,
            PayloadJson = JsonSerializer.Serialize(new
            {
                schemaVersion = "1.0",
                previousRevision,
                previousAuthorizationInheritable = previousInheritable,
                authorizationInheritable = entity.AuthorizationInheritable
            }),
            OccurredAt = now
        };
        await dbContext.AuthorityOutboxEvents.AddAsync(audit, cancellationToken);
        return audit.Id;
    }

    public Task<AuthorizationRule> UpsertPolicyAsync(AuthorizationRuleUpsertRequest request, CancellationToken cancellationToken)
        => UpsertRuleAsync(request, dbContext.ProjectAuthorizationPolicies, AuthorizationRuleSource.PolicyDerived, static revision => revision.PolicyRevision++, cancellationToken);

    public Task<AuthorizationRule> UpsertExplicitGrantAsync(AuthorizationRuleUpsertRequest request, CancellationToken cancellationToken)
        => UpsertRuleAsync(request, dbContext.ProjectExplicitGrants, AuthorizationRuleSource.ExplicitGrant, static revision => revision.GrantRevision++, cancellationToken);

    public async Task<EffectiveRightsResult> EvaluateAsync(
        string projectId,
        string principalId,
        IReadOnlyList<string> rights,
        string? resourceType,
        string? resourceId,
        CancellationToken cancellationToken)
    {
        var project = ProjectContext.Normalize(projectId);
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: false);
        var authorityScope = EffectiveRightsAuthorityScope.FromActor(actor);
        var authority = await dbContext.ReadEffectiveRightsAuthorityAsync(
            project, principalId, rights, authorityScope.TenantId, authorityScope.OwnerUserId, cancellationToken);
        return evaluator.Evaluate(new EffectiveRightsRequest(
            project, principalId, rights, authority.Edges, authority.Rules, authority.Revisions, resourceType, resourceId)
        {
            AuthorityScope = authorityScope,
            AuthorityStamp = authority.AuthorityStamp
        });
    }

    public async Task<TopologyEdgeRevisionResult?> ReadTopologyEdgeRevisionAsync(
        TopologyEdgeRevisionRequest request, CancellationToken cancellationToken)
    {
        var edge = TopologyImpactPreview.NormalizeEdge(request);
        var actor = AuthorizeTopologyRead(edge.ParentProjectId, edge.ChildProjectId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TopologyReadTimeout);
        try
        {
            var revision = await dbContext.ReadTopologyEdgeRevisionAsync(edge, actor.TenantId!.Value, actor.UserId!.Value, deadline.Token);
            if (revision is <= 0) throw new TopologyImpactPreviewUnavailableException();
            return revision.HasValue ? new(edge.ParentProjectId, edge.ChildProjectId, edge.Dimension, revision.Value) : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TopologyImpactPreviewUnavailableException();
        }
    }

    public async Task<TopologyImpactPreviewResult?> PreviewDisablingEdgeAsync(
        TopologyImpactPreviewRequest request, CancellationToken cancellationToken)
    {
        var normalized = TopologyImpactPreview.Normalize(request);
        var actor = AuthorizeTopologyRead(normalized.ParentProjectId, normalized.ChildProjectId);
        var principal = actor.UserId!.Value.ToString("D");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TopologyReadTimeout);
        try
        {
            var snapshot = await dbContext.ReadTopologyImpactAuthorityAsync(
                normalized, principal, actor.TenantId!.Value, actor.UserId.Value,
                TopologyImpactPreview.MaxProjects, TopologyImpactPreview.MaxEdges, TopologyImpactPreview.MaxRules, deadline.Token);
            return snapshot is null ? null : TopologyImpactPreview.Compare(normalized, principal, snapshot, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TopologyImpactPreviewUnavailableException();
        }
    }

    public async Task<TopologyPreviewEdgesPage> ListTopologyPreviewEdgesAsync(
        TopologyPreviewEdgesQuery query, CancellationToken cancellationToken)
    {
        var normalized = TopologyImpactPreview.NormalizeEdgesQuery(query);
        var actor = AuthorizeTopologyChild(normalized.ChildProjectId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TopologyReadTimeout);
        try
        {
            var items = await dbContext.ReadTopologyPreviewEdgesAsync(normalized, actor.TenantId!.Value, actor.UserId!.Value,
                ProjectContext.IdentityKeys(actor.AllowedProjectIds), deadline.Token);
            return new(normalized.ChildProjectId, items.Take(normalized.Limit).ToArray(), normalized.Limit,
                normalized.Offset, items.Count > normalized.Limit);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TopologyImpactPreviewUnavailableException();
        }
    }

    public async Task<TopologyImpactCoverageResult?> PreviewTopologyImpactCoverageAsync(
        TopologyImpactCoverageRequest request, CancellationToken cancellationToken)
    {
        var (normalized, actor) = AuthorizeTopologyCoverage(request);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TopologyReadTimeout);
        try
        {
            var snapshot = await dbContext.ReadTopologyImpactCoverageAsync(normalized,
                actor.TenantId!.Value, actor.UserId!.Value, TopologyImpactCoverageLimits.MaxProjects,
                TopologyImpactCoverageLimits.MaxEdges, TopologyImpactCoverageLimits.MaxRules, deadline.Token);
            if (snapshot is null)
                return null;

            var result = TopologyImpactCoverageAnalysis.Compare(normalized, actor.UserId.Value, snapshot, deadline.Token);
            if (string.IsNullOrWhiteSpace(actor.AuthenticationSessionId))
                return result;

            var protector = topologyProofProtector ?? throw new TopologyImpactPreviewUnavailableException();
            var proof = TopologyImpactApprovalProof.Create(normalized, actor, snapshot, clock.UtcNow);
            return result with { PreviewToken = proof.Protect(protector), PreviewExpiresAt = proof.ExpiresAt };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TopologyImpactPreviewUnavailableException();
        }
    }

    public async Task<TopologyImpactApplyResult> ApplyTopologyEdgeDisableAsync(
        TopologyImpactApplyRequest request, CancellationToken cancellationToken)
    {
        var (normalized, actor) = AuthorizeTopologyCoverage(
            new(request.ParentProjectId, request.ChildProjectId, request.Dimension, request.ExpectedRevision));
        if (string.IsNullOrWhiteSpace(actor.AuthenticationSessionId))
            throw new UnauthorizedAccessException("Topology apply requires an interactive session.");
        if (normalized.ExpectedRevision == long.MaxValue)
            throw new ArgumentException("The topology revision cannot be advanced.");

        var protector = topologyProofProtector ?? throw new TopologyImpactPreviewUnavailableException();
        var proof = TopologyImpactApprovalProof.Read(request.PreviewToken, protector, normalized, actor, clock.UtcNow);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TopologyReadTimeout);
        var token = deadline.Token;
        try
        {
            await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            if (!transaction.OwnsTransaction)
                throw new TopologyImpactPreviewUnavailableException();

            // The storage read acquires the shared authority write lock and keeps it for this transaction.
            var snapshot = await dbContext.ReadTopologyImpactCoverageForApplyAsync(normalized,
                actor.TenantId!.Value, actor.UserId!.Value, TopologyImpactCoverageLimits.MaxProjects,
                TopologyImpactCoverageLimits.MaxEdges, TopologyImpactCoverageLimits.MaxRules, token)
                ?? throw new SafeEditConflictException(SafeEditConflictCodes.StaleReadVersion);
            proof.RequireCurrent(snapshot, clock.UtcNow);

            var entity = await dbContext.ProjectHierarchies.SingleOrDefaultAsync(row =>
                row.Id == snapshot.TargetEdgeId && row.TenantId == actor.TenantId && row.OwnerUserId == actor.UserId &&
                row.Revision == normalized.ExpectedRevision && row.AuthorizationInheritable, token)
                ?? throw new SafeEditConflictException(SafeEditConflictCodes.StaleReadVersion);
            var now = clock.UtcNow;
            entity.AuthorizationInheritable = false;
            entity.Revision++;
            entity.UpdatedAt = now;
            var auditId = await StageTopologyMutationAsync(entity, normalized.ExpectedRevision, true, now, token);
            await dbContext.SaveChangesAsync(token);
            await transaction.CommitAsync(token);

            evaluator.InvalidateProjects(FindAuthorizationDescendants(
                normalized.ChildProjectId, snapshot.Edges.Select(row => row.Edge)));
            return new(entity.Revision, entity.AuthorizationInheritable, auditId);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new SafeEditConflictException(SafeEditConflictCodes.StaleReadVersion);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TopologyImpactPreviewUnavailableException();
        }
    }

    private (TopologyImpactCoverageRequest Request, ContextHubRequestActor Actor) AuthorizeTopologyCoverage(TopologyImpactCoverageRequest request)
    {
        var edge = TopologyImpactPreview.NormalizeEdge(new(request.ParentProjectId, request.ChildProjectId, request.Dimension));
        if (request.ExpectedRevision <= 0)
            throw new ArgumentException("An exact topology revision is required.");

        var actor = AuthorizeTopologyRead(edge.ParentProjectId, edge.ChildProjectId);
        if (!actor.IsInteractiveUser || actor.Role is not (TenantUserRole.Owner or TenantUserRole.Admin) ||
            actor.AllowedProjectIds.Count != 0 || actor.TenantId == Guid.Empty || actor.UserId == Guid.Empty)
            throw new UnauthorizedAccessException("Topology coverage requires an unrestricted interactive administrator.");

        return (new(edge.ParentProjectId, edge.ChildProjectId, edge.Dimension, request.ExpectedRevision), actor);
    }

    private ContextHubRequestActor AuthorizeTopologyRead(string parentProjectId, string childProjectId)
    {
        var actor = AuthorizeTopologyChild(childProjectId);
        ActorAuthorization.EnsureProjectAllowed(actor, parentProjectId, write: false);
        return actor;
    }

    private ContextHubRequestActor AuthorizeTopologyChild(string childProjectId)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        if (actor.IsServiceActor)
            throw new UnauthorizedAccessException("An owner-scoped identity is required.");

        ActorAuthorization.EnsureProjectAllowed(actor, childProjectId, write: true);
        return actor;
    }

    public async Task<CanonicalTagSuggestion> SuggestTagAsync(CanonicalTagSuggestionRequest request, CancellationToken cancellationToken)
    {
        var project = ProjectContext.Normalize(request.ProjectId);
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        var name = RequireText(request.SuggestedName, nameof(request.SuggestedName), 200);
        var rationale = RequireText(request.Rationale, nameof(request.Rationale), 2000);
        var now = clock.UtcNow;
        var suggestion = new CanonicalTagSuggestion
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = project,
            SuggestedName = name,
            NormalizedName = CanonicalTagResolver.NormalizeTag(name),
            Rationale = rationale,
            CreatedAt = now,
            UpdatedAt = now
        };
        await dbContext.CanonicalTagSuggestions.AddAsync(suggestion, cancellationToken);
        await BumpRevisionAsync(project, static revision => revision.TagRevision++, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return suggestion;
    }

    private async Task<AuthorizationRule> UpsertRuleAsync<TEntity>(
        AuthorizationRuleUpsertRequest request,
        DbSet<TEntity> set,
        AuthorizationRuleSource source,
        Action<ProjectSecurityRevision> bump,
        CancellationToken cancellationToken)
        where TEntity : class, new()
    {
        var project = ProjectContext.Normalize(request.ProjectId);
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        ValidateRuleRequest(request);
        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // Rule writers share the topology lock so the new revision and descendant discovery
        // observe the same committed graph, including the first write to a project's revision row.
        await dbContext.AcquireTransactionLockAsync(AuthorizationWriteLockKey, cancellationToken);
        var id = request.Id ?? Guid.NewGuid();
        var query = Scope(set, actor);
        var entity = request.Id.HasValue ? await query.SingleOrDefaultAsync(x => EF.Property<Guid>(x, "Id") == id, cancellationToken) : null;
        var currentRevision = entity is null ? 0 : Get<TEntity, long>(entity, "Revision");
        if (currentRevision != request.ExpectedRevision ||
            entity is not null && !ProjectContext.Matches(Get<TEntity, string>(entity, "ProjectId"), project))
            throw new DbUpdateConcurrencyException("Authorization rule revision or project conflict; reload before retrying.");
        var nextRevision = checked(currentRevision + 1);
        var now = clock.UtcNow;
        entity ??= new TEntity();
        Set(entity, "Id", id);
        Set(entity, "TenantId", actor.TenantId);
        Set(entity, "OwnerUserId", actor.UserId);
        Set(entity, "ProjectId", project);
        Set(entity, "PrincipalId", request.PrincipalId.Trim());
        Set(entity, "Right", request.Right.Trim());
        Set(entity, "Effect", request.Effect);
        Set(entity, "ResourceType", request.ResourceType?.Trim());
        Set(entity, "ResourceId", request.ResourceId?.Trim());
        Set(entity, "EvidenceRef", request.EvidenceRef.Trim());
        Set(entity, "Revision", nextRevision);
        Set(entity, "UpdatedAt", now);
        if (currentRevision == 0)
        {
            Set(entity, "CreatedAt", now);
            await set.AddAsync(entity, cancellationToken);
        }
        var authorizationEdges = await Scope(dbContext.ProjectHierarchies.AsNoTracking(), actor)
            .Where(x => x.AuthorizationInheritable)
            .Select(MapEdgeExpression)
            .ToArrayAsync(cancellationToken);
        await BumpRevisionAsync(project, bump, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        evaluator.InvalidateProjects(FindAuthorizationDescendants(project, authorizationEdges));
        return new AuthorizationRule(project, request.PrincipalId.Trim(), request.Right.Trim(), request.Effect, source, request.EvidenceRef.Trim(), request.ResourceType?.Trim(), request.ResourceId?.Trim());
    }

    private async Task BumpRevisionAsync(string projectId, Action<ProjectSecurityRevision> bump, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var row = await Scope(dbContext.ProjectSecurityRevisions, actor).SingleOrDefaultAsync(x => Memory.Application.ProjectContext.Matches(x.ProjectId, projectId), cancellationToken);
        if (row is null)
        {
            row = new ProjectSecurityRevision { TenantId = actor.TenantId, OwnerUserId = actor.UserId, ProjectId = projectId };
            await dbContext.ProjectSecurityRevisions.AddAsync(row, cancellationToken);
        }
        bump(row);
        row.UpdatedAt = clock.UtcNow;
    }

    private static IQueryable<TEntity> Scope<TEntity>(IQueryable<TEntity> query, ContextHubRequestActor actor) where TEntity : class
    {
        var scope = EffectiveRightsAuthorityScope.FromActor(actor);
        return scope.TenantId is null ? query : scope.OwnerUserId is null
            ? query.Where(x => EF.Property<Guid?>(x, "TenantId") == scope.TenantId)
            : query.Where(x => EF.Property<Guid?>(x, "TenantId") == scope.TenantId && EF.Property<Guid?>(x, "OwnerUserId") == scope.OwnerUserId);
    }

    private static readonly System.Linq.Expressions.Expression<Func<ProjectHierarchy, AuthorizationTopologyEdge>> MapEdgeExpression =
        x => new AuthorizationTopologyEdge(x.ParentProjectId, x.ChildProjectId, x.Dimension, x.AuthorizationInheritable, x.Revision);

    private static HashSet<string> FindAuthorizationDescendants(string projectId, IEnumerable<AuthorizationTopologyEdge> edges)
    {
        var result = new HashSet<string>(ProjectContext.IdentityComparer) { projectId };
        var queue = new Queue<string>();
        queue.Enqueue(projectId);
        var edgeArray = edges.Where(x => x.AuthorizationInheritable).ToArray();
        while (queue.TryDequeue(out var parent))
        {
            foreach (var child in edgeArray.Where(x => Memory.Application.ProjectContext.Matches(x.ParentProjectId, parent)).Select(x => x.ChildProjectId))
            {
                if (result.Add(child)) queue.Enqueue(child);
            }
        }
        return result;
    }

    private static void ValidateRuleRequest(AuthorizationRuleUpsertRequest request)
    {
        _ = RequireText(request.PrincipalId, nameof(request.PrincipalId), 300);
        _ = RequireText(request.Right, nameof(request.Right), 200);
        _ = RequireText(request.EvidenceRef, nameof(request.EvidenceRef), 2000);
        if ((request.ResourceType is null) != (request.ResourceId is null)) throw new ArgumentException("ResourceType and ResourceId must be supplied together.");
        if (request.ExpectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(request.ExpectedRevision));
    }

    private static string RequireText(string value, string name, int maxLength)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > maxLength) throw new ArgumentException($"{name} is required and must not exceed {maxLength} characters.", name);
        return trimmed;
    }

    private static void Set<TEntity, TValue>(TEntity entity, string property, TValue value) where TEntity : class
        => typeof(TEntity).GetProperty(property)!.SetValue(entity, value);

    private static TValue Get<TEntity, TValue>(TEntity entity, string property) where TEntity : class
        => (TValue)typeof(TEntity).GetProperty(property)!.GetValue(entity)!;
}

public sealed record AuthorizationTopologyEdge(
    string ParentProjectId,
    string ChildProjectId,
    string Dimension,
    bool AuthorizationInheritable,
    long Revision);

public sealed record AuthorizationRule(
    string ProjectId,
    string PrincipalId,
    string Right,
    AuthorizationEffect Effect,
    AuthorizationRuleSource Source,
    string EvidenceRef,
    string? ResourceType = null,
    string? ResourceId = null);

public sealed record SecurityRevisionVector(long Topology, long Policy, long Grant, long Tag);

public sealed record EffectiveRightsAuthoritySnapshot(
    IReadOnlyList<AuthorizationTopologyEdge> Edges,
    IReadOnlyList<AuthorizationRule> Rules,
    SecurityRevisionVector Revisions)
{
    internal string? AuthorityStamp { get; init; }
}

internal readonly record struct EffectiveRightsAuthorityScope(Guid? TenantId, Guid? OwnerUserId)
{
    internal static EffectiveRightsAuthorityScope FromActor(ContextHubRequestActor actor)
        => actor.HasUser ? new(actor.TenantId, actor.IsServiceActor ? null : actor.UserId) : default;
}

public sealed record EffectiveRightsRequest(
    string ProjectId,
    string PrincipalId,
    IReadOnlyList<string> Rights,
    IReadOnlyList<AuthorizationTopologyEdge> Edges,
    IReadOnlyList<AuthorizationRule> Rules,
    SecurityRevisionVector Revisions,
    string? ResourceType = null,
    string? ResourceId = null)
{
    internal EffectiveRightsAuthorityScope AuthorityScope { get; init; }
    internal string? AuthorityStamp { get; init; }
}

public sealed record EffectiveRightDecision(
    string Right,
    bool Allowed,
    string Tier,
    IReadOnlyList<string> Evidence,
    string Explanation);

public sealed record EffectiveRightsResult(
    string ProjectId,
    string PrincipalId,
    SecurityRevisionVector Revisions,
    IReadOnlyList<EffectiveRightDecision> Decisions);

public interface IEffectiveRightsEvaluator
{
    EffectiveRightsResult Evaluate(EffectiveRightsRequest request);
    void InvalidateProject(string projectId);
    void InvalidateProjects(IEnumerable<string> projectIds);
}

public readonly record struct EffectiveRightsRevisionScope(string ProjectKey, Guid? TenantId, Guid? OwnerUserId);

internal readonly record struct EffectiveRightsAuthorityGeneration(SecurityRevisionVector Revisions, string? AuthorityStamp);

public sealed class EffectiveRightsEvaluator : IEffectiveRightsEvaluator
{
    private const int ReconciliationBatchSize = 64;
    private readonly object cacheLock = new();
    private readonly ConcurrentDictionary<CacheKey, CacheEntry> cache = new();
    private readonly LinkedList<CacheKey> reconciliationOrder = new();

    public EffectiveRightsResult Evaluate(EffectiveRightsRequest request)
    {
        Validate(request);
        var projectId = Normalize(request.ProjectId);
        var scope = new EffectiveRightsRevisionScope(ProjectContext.IdentityKey(projectId),
            request.AuthorityScope.TenantId, request.AuthorityScope.OwnerUserId);
        var rights = NormalizeRights(request.Rights);
        var key = new CacheKey(scope, projectId, request.PrincipalId.Trim(), request.ResourceType, request.ResourceId,
            request.Revisions, request.AuthorityStamp, BuildRightsKey(rights));
        if (cache.TryGetValue(key, out var hit))
            return hit.Result;

        var result = EvaluateCore(request, rights);
        lock (cacheLock)
        {
            if (cache.TryGetValue(key, out hit))
                return hit.Result;

            cache[key] = new(result, reconciliationOrder.AddLast(key));
            return result;
        }
    }

    internal static EffectiveRightsResult EvaluateWithoutCache(EffectiveRightsRequest request)
    {
        Validate(request);
        return EvaluateCore(request, NormalizeRights(request.Rights));
    }

    public void InvalidateProject(string projectId)
    {
        var identity = ProjectContext.IdentityKey(Normalize(projectId));
        foreach (var key in cache.Keys.Where(key => key.Scope.ProjectKey == identity))
        {
            lock (cacheLock)
            {
                if (cache.TryGetValue(key, out var entry))
                    Remove(key, entry);
            }
        }
    }

    public void InvalidateProjects(IEnumerable<string> projectIds)
    {
        foreach (var projectId in projectIds.Distinct(ProjectContext.IdentityComparer))
        {
            InvalidateProject(projectId);
        }
    }

    public Task<int> ReconcileCacheBatchAsync(
        Func<IReadOnlyList<EffectiveRightsRevisionScope>, CancellationToken,
            Task<IReadOnlyDictionary<EffectiveRightsRevisionScope, SecurityRevisionVector>>> readRevisions,
        CancellationToken cancellationToken)
        => ReconcileAuthorityCacheBatchAsync(async (scopes, token) =>
            (await readRevisions(scopes, token)).ToDictionary(pair => pair.Key,
                pair => new EffectiveRightsAuthorityGeneration(pair.Value, null)), cancellationToken);

    internal async Task<int> ReconcileAuthorityCacheBatchAsync(
        Func<IReadOnlyList<EffectiveRightsRevisionScope>, CancellationToken,
            Task<IReadOnlyDictionary<EffectiveRightsRevisionScope, EffectiveRightsAuthorityGeneration>>> readGenerations,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<CacheEntry> batch;
        lock (cacheLock)
        {
            var count = Math.Min(reconciliationOrder.Count, ReconciliationBatchSize);
            batch = new(count);
            // Rotate live entries without enumerating the entire cache or retaining removed keys.
            for (var index = 0; index < count; index++)
            {
                var node = reconciliationOrder.First!;
                batch.Add(cache[node.Value]);
                reconciliationOrder.RemoveFirst();
                reconciliationOrder.AddLast(node);
            }
        }

        if (batch.Count == 0)
            return 0;

        var scopes = batch.Select(entry => entry.Node.Value.Scope).Distinct().ToArray();
        var generations = await readGenerations(scopes, cancellationToken);
        lock (cacheLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var removed = 0;
            foreach (var entry in batch)
            {
                var key = entry.Node.Value;
                if (generations.TryGetValue(key.Scope, out var generation) &&
                    (key.Revisions != generation.Revisions ||
                        (key.AuthorityStamp is not null && generation.AuthorityStamp is not null &&
                            key.AuthorityStamp != generation.AuthorityStamp)) &&
                    cache.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    Remove(key, entry);
                    removed++;
                }
            }

            return removed;
        }
    }

    private void Remove(CacheKey key, CacheEntry entry)
    {
        cache.TryRemove(key, out _);
        reconciliationOrder.Remove(entry.Node);
    }

    private readonly record struct CacheKey(
        EffectiveRightsRevisionScope Scope, string ProjectId, string PrincipalId, string? ResourceType,
        string? ResourceId, SecurityRevisionVector Revisions, string? AuthorityStamp, string Rights);
    private sealed record CacheEntry(EffectiveRightsResult Result, LinkedListNode<CacheKey> Node);

    private static EffectiveRightsResult EvaluateCore(EffectiveRightsRequest request, IReadOnlyList<string> rights)
    {
        var projectId = Normalize(request.ProjectId);
        var principal = request.PrincipalId.Trim();
        var rules = request.Rules
            .Where(x => PrincipalMatches(x.PrincipalId, principal))
            .ToArray();
        var paths = BuildAncestorPaths(projectId, request.Edges);
        var decisions = rights
            .Select(right => EvaluateRight(projectId, right, request.ResourceType, request.ResourceId, paths, rules))
            .ToArray();
        return new EffectiveRightsResult(projectId, principal, request.Revisions, decisions);
    }

    private static EffectiveRightDecision EvaluateRight(
        string projectId,
        string right,
        string? resourceType,
        string? resourceId,
        IReadOnlyList<IReadOnlyList<string>> paths,
        IReadOnlyList<AuthorizationRule> rules)
    {
        var inherited = new List<AuthorizationRule>();
        foreach (var path in paths)
        {
            var nearest = path
                .Select(ancestor => rules.Where(rule => IsProjectRule(rule, ancestor, right)).ToArray())
                .FirstOrDefault(candidate => candidate.Length > 0);
            if (nearest is not null)
            {
                inherited.AddRange(nearest);
            }
        }

        var targetProject = rules.Where(rule => IsProjectRule(rule, projectId, right)).ToArray();
        var targetResource = resourceType is null || resourceId is null
            ? []
            : rules.Where(rule =>
                Memory.Application.ProjectContext.Matches(Normalize(rule.ProjectId), projectId) &&
                string.Equals(rule.Right, right, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(rule.ResourceType, resourceType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(rule.ResourceId, resourceId, StringComparison.OrdinalIgnoreCase)).ToArray();

        var (tier, selected) = targetResource.Length > 0
            ? ("Resource", targetResource)
            : targetProject.Length > 0
                ? ("Project", targetProject)
                : inherited.Count > 0
                    ? ("Inherited", inherited.ToArray())
                    : ("DefaultDeny", Array.Empty<AuthorizationRule>());
        var allowed = selected.Length > 0 && selected.All(x => x.Effect != AuthorizationEffect.Deny) && selected.Any(x => x.Effect == AuthorizationEffect.Allow);
        var evidence = selected.Select(x => x.EvidenceRef).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var sourceSummary = selected.Length == 0
            ? "No applicable rule was found."
            : $"{selected.Count(x => x.Source == AuthorizationRuleSource.PolicyDerived)} policy-derived and {selected.Count(x => x.Source == AuthorizationRuleSource.ExplicitGrant)} explicit rule(s) were evaluated.";
        var explanation = allowed
            ? $"Allowed at {tier} tier. {sourceSummary}"
            : $"Denied at {tier} tier; deny wins within the selected tier. {sourceSummary}";
        return new EffectiveRightDecision(right, allowed, tier, evidence, explanation);
    }

    private static IReadOnlyList<IReadOnlyList<string>> BuildAncestorPaths(string projectId, IReadOnlyList<AuthorizationTopologyEdge> edges)
    {
        var parents = edges
            .Where(x => x.AuthorizationInheritable)
            .GroupBy(x => Normalize(x.ChildProjectId), ProjectContext.IdentityComparer)
            .ToDictionary(
                group => group.Key,
                group => group.Select(x => Normalize(x.ParentProjectId)).Distinct(ProjectContext.IdentityComparer).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
                ProjectContext.IdentityComparer);
        var results = new List<IReadOnlyList<string>>();
        Walk(projectId, [], new HashSet<string>(ProjectContext.IdentityComparer) { projectId });
        return results;

        void Walk(string current, List<string> path, HashSet<string> visiting)
        {
            if (!parents.TryGetValue(current, out var currentParents) || currentParents.Length == 0)
            {
                results.Add(path.ToArray());
                return;
            }

            foreach (var parent in currentParents)
            {
                if (!visiting.Add(parent))
                {
                    throw new InvalidOperationException("Authorization topology contains a cycle; evaluation failed closed.");
                }

                path.Add(parent);
                Walk(parent, path, visiting);
                path.RemoveAt(path.Count - 1);
                visiting.Remove(parent);
            }
        }
    }

    private static bool IsProjectRule(AuthorizationRule rule, string projectId, string right)
        => Memory.Application.ProjectContext.Matches(Normalize(rule.ProjectId), projectId)
            && string.Equals(rule.Right, right, StringComparison.OrdinalIgnoreCase)
            && rule.ResourceType is null
            && rule.ResourceId is null;

    private static bool PrincipalMatches(string candidate, string requested)
        => candidate == "*" || string.Equals(candidate, requested, StringComparison.OrdinalIgnoreCase);

    private static void Validate(EffectiveRightsRequest request)
    {
        _ = Normalize(request.ProjectId);
        if (string.IsNullOrWhiteSpace(request.PrincipalId)) throw new ArgumentException("PrincipalId is required.");
        if (request.Rights.Count == 0) throw new ArgumentException("At least one right is required.");
        if ((request.ResourceType is null) != (request.ResourceId is null)) throw new ArgumentException("ResourceType and ResourceId must be supplied together.");
        if (request.Revisions is { Topology: < 0 } or { Policy: < 0 } or { Grant: < 0 } or { Tag: < 0 }) throw new ArgumentException("Security revisions cannot be negative.");
    }

    private static string[] NormalizeRights(IReadOnlyList<string> rights)
        => rights.Where(right => !string.IsNullOrWhiteSpace(right)).Select(right => right.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(right => right, StringComparer.OrdinalIgnoreCase).ToArray();

    private static string BuildRightsKey(IReadOnlyList<string> rights)
    {
        var key = new StringBuilder();
        foreach (var right in rights)
            key.Append(right.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(right);
        return key.ToString();
    }

    private static string Normalize(string projectId)
        => ProjectContext.Normalize(projectId);
}

public sealed record CanonicalTagCandidate(Guid DefinitionId, string CanonicalName, string MatchKind, double Score);
public sealed record CanonicalTagResourceHit(Guid DefinitionId, string CanonicalName, string ResourceType, string ResourceId, double Score);
public sealed record CanonicalTagResolution(IReadOnlyList<CanonicalTagCandidate> Candidates, IReadOnlyList<CanonicalTagResourceHit> Resources);

public interface ICanonicalTagResolver
{
    CanonicalTagResolution Resolve(
        string query,
        IReadOnlyList<CanonicalTagDefinition> definitions,
        IReadOnlyList<CanonicalTagAlias> aliases,
        IReadOnlyList<CanonicalTagBinding> bindings,
        IReadOnlySet<string> authorizedResourceKeys,
        int limit = 20);
}

public sealed class CanonicalTagResolver : ICanonicalTagResolver
{
    public CanonicalTagResolution Resolve(
        string query,
        IReadOnlyList<CanonicalTagDefinition> definitions,
        IReadOnlyList<CanonicalTagAlias> aliases,
        IReadOnlyList<CanonicalTagBinding> bindings,
        IReadOnlySet<string> authorizedResourceKeys,
        int limit = 20)
    {
        var normalized = NormalizeTag(query);
        if (normalized.Length == 0) throw new ArgumentException("Tag query is required.", nameof(query));
        var aliasesByDefinition = aliases.GroupBy(x => x.DefinitionId).ToDictionary(x => x.Key, x => x.Select(a => a.NormalizedAlias).ToArray());
        var candidates = definitions.Select(definition => Score(definition, aliasesByDefinition.GetValueOrDefault(definition.Id, []), normalized))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.CanonicalName, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 100))
            .ToArray();
        var allowedBindings = bindings.Where(binding => authorizedResourceKeys.Contains(ResourceKey(binding.ProjectId, binding.ResourceType, binding.ResourceId))).ToArray();
        var definitionsById = definitions.ToDictionary(x => x.Id);
        var scoreByDefinition = candidates.ToDictionary(x => x.DefinitionId, x => x.Score);
        var resources = allowedBindings
            .Where(x => scoreByDefinition.ContainsKey(x.DefinitionId) && definitionsById.ContainsKey(x.DefinitionId))
            .Select(x => new CanonicalTagResourceHit(x.DefinitionId, definitionsById[x.DefinitionId].CanonicalName, x.ResourceType, x.ResourceId, scoreByDefinition[x.DefinitionId]))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.ResourceId, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 100))
            .ToArray();
        return new CanonicalTagResolution(candidates, resources);
    }

    public static string NormalizeTag(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();
        var builder = new StringBuilder(normalized.Length);
        var previousSeparator = false;
        foreach (var character in normalized)
        {
            var separator = char.IsWhiteSpace(character) || character is '-' or '_';
            if (separator)
            {
                if (!previousSeparator && builder.Length > 0) builder.Append('-');
                previousSeparator = true;
            }
            else if (char.GetUnicodeCategory(character) is not UnicodeCategory.Control and not UnicodeCategory.Format)
            {
                builder.Append(character);
                previousSeparator = false;
            }
        }
        return builder.ToString().Trim('-');
    }

    public static string ResourceKey(string projectId, string resourceType, string resourceId)
        => $"{ProjectContext.Normalize(projectId)}\n{resourceType.Trim().ToUpperInvariant()}\n{resourceId.Trim()}";

    private static CanonicalTagCandidate Score(CanonicalTagDefinition definition, IReadOnlyList<string> aliases, string query)
    {
        var canonical = NormalizeTag(definition.NormalizedName.Length == 0 ? definition.CanonicalName : definition.NormalizedName);
        if (canonical == query) return new(definition.Id, definition.CanonicalName, "Canonical", 1);
        if (aliases.Any(alias => NormalizeTag(alias) == query)) return new(definition.Id, definition.CanonicalName, "Alias", 0.98);
        var tokens = canonical.Split('-', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var queryTokens = query.Split('-', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var union = tokens.Union(queryTokens).Count();
        var score = union == 0 ? 0 : (double)tokens.Intersect(queryTokens).Count() / union;
        return new(definition.Id, definition.CanonicalName, score > 0 ? "SemanticCandidate" : "None", score * 0.8);
    }
}

public static class AuthorizationTopologyValidator
{
    public static void ValidateMutation(
        IReadOnlyList<AuthorizationTopologyEdge> current,
        AuthorizationTopologyEdge replacement,
        long expectedRevision)
    {
        if (replacement.Revision != expectedRevision + 1) throw new InvalidOperationException("Topology revision conflict; reload before retrying.");
        if (!replacement.AuthorizationInheritable) return;

        var candidate = current.Where(x => !(string.Equals(x.Dimension, replacement.Dimension, StringComparison.Ordinal)
            && Memory.Application.ProjectContext.Matches(x.ParentProjectId, replacement.ParentProjectId)
            && Memory.Application.ProjectContext.Matches(x.ChildProjectId, replacement.ChildProjectId))).Append(replacement).ToArray();
        _ = new EffectiveRightsEvaluator().Evaluate(new EffectiveRightsRequest(
            replacement.ChildProjectId,
            "topology-validation",
            ["topology.validate"],
            candidate,
            [],
            new SecurityRevisionVector(replacement.Revision, 0, 0, 0)));
    }
}
