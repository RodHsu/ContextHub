using System.Data;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public enum MemoryCanonicalTagTargetKind
{
    Project,
    Knowledge
}

public sealed record MemoryCanonicalTagCandidate(Guid DefinitionId, string Name, long DefinitionRevision);
public sealed record MemoryCanonicalTagBindingItem(Guid BindingId, Guid DefinitionId, string Name, long DefinitionRevision);

public sealed record MemoryCanonicalTagCandidatesResult(
    Guid TargetId, string ProjectId, int TargetVersion, int Offset, bool HasMore, IReadOnlyList<MemoryCanonicalTagCandidate> Items);

public sealed record MemoryCanonicalTagBindingsResult(
    Guid TargetId, string ProjectId, int TargetVersion, int Offset, bool HasMore, IReadOnlyList<MemoryCanonicalTagBindingItem> Items);

public sealed record MemoryCanonicalTagAssignmentRequest(
    Guid TargetId, string ProjectId, int ExpectedTargetVersion, Guid DefinitionId, long ExpectedDefinitionRevision, string RequestId);

public sealed record MemoryCanonicalTagAssignmentReceipt(
    Guid ReceiptId, Guid TargetId, string ProjectId, int TargetVersion, Guid DefinitionId, Guid BindingId, string RequestId,
    long PreviousDefinitionRevision, long DefinitionRevision, DateTimeOffset AssignedAt, bool Replayed = false);

public static class MemoryCanonicalTagAssignmentConflicts
{
    public const string TargetObservationChanged = nameof(TargetObservationChanged);
    public const string InactiveDefinition = nameof(InactiveDefinition);
    public const string StaleDefinitionRevision = nameof(StaleDefinitionRevision);
    public const string DefinitionRevisionLimit = nameof(DefinitionRevisionLimit);
    public const string AlreadyAssigned = nameof(AlreadyAssigned);
    public const string HistoricalBinding = nameof(HistoricalBinding);
    public const string RequestIdentityMismatch = nameof(RequestIdentityMismatch);
}

public sealed class MemoryCanonicalTagAssignmentConflictException(string code, long? definitionRevision = null) : Exception(code)
{
    public string Code { get; } = code;
    public long? DefinitionRevision { get; } = definitionRevision;
}

public interface IMemoryCanonicalTagAssignmentService
{
    Task<MemoryCanonicalTagBindingsResult> ListAsync(
        MemoryCanonicalTagTargetKind kind, string? projectId, Guid? targetId, int offset, int limit, CancellationToken cancellationToken);

    Task<MemoryCanonicalTagCandidatesResult> ListCandidatesAsync(
        MemoryCanonicalTagTargetKind kind, string? projectId, Guid? targetId, string? search, int offset, int limit, CancellationToken cancellationToken);

    Task<MemoryCanonicalTagAssignmentReceipt> AssignAsync(
        MemoryCanonicalTagTargetKind kind, MemoryCanonicalTagAssignmentRequest request, CancellationToken cancellationToken);
}

public sealed class MemoryCanonicalTagAssignmentService(
    IApplicationDbContext dbContext, IRequestActorAccessor actorAccessor, IMaintenanceCoordinator maintenanceCoordinator, IClock clock)
    : IMemoryCanonicalTagAssignmentService
{
    public async Task<MemoryCanonicalTagBindingsResult> ListAsync(
        MemoryCanonicalTagTargetKind kind, string? projectId, Guid? targetId, int offset, int limit, CancellationToken cancellationToken)
    {
        var scope = RequireAuthority(kind, projectId, targetId, write: false);
        ValidatePage(offset, limit);
        var target = await ReadTargetAsync(scope, targetId, cancellationToken);
        var current = CurrentTarget(scope, target);
        var rows = await (
            from binding in Bindings(scope, target.Id)
            join definition in Definitions(scope).AsNoTracking() on binding.DefinitionId equals definition.Id
            where binding.Status == "Active" && definition.Status == CanonicalTagStatus.Active && current.Any()
            orderby definition.NormalizedName, definition.Id
            select new MemoryCanonicalTagBindingItem(binding.Id, definition.Id, definition.CanonicalName, definition.Revision))
            .Skip(offset).Take(limit + 1).ToArrayAsync(cancellationToken);
        if (rows.Length == 0 && !await current.AnyAsync(cancellationToken)) throw Unavailable();
        return new(target.Id, target.ProjectId, target.Version, offset, rows.Length > limit, rows.Take(limit).ToArray());
    }

    public async Task<MemoryCanonicalTagCandidatesResult> ListCandidatesAsync(
        MemoryCanonicalTagTargetKind kind, string? projectId, Guid? targetId, string? search, int offset, int limit,
        CancellationToken cancellationToken)
    {
        var scope = RequireAuthority(kind, projectId, targetId, write: true);
        ValidatePage(offset, limit);
        var searchText = search?.Trim() ?? string.Empty;
        if (searchText.Length > 100 || searchText.Any(char.IsControl))
            throw new ArgumentException("A valid canonical tag search is required.");
        await maintenanceCoordinator.EnsureWriteAllowedAsync("memory_canonical_tag_assignment", cancellationToken);

        var target = await ReadTargetAsync(scope, targetId, cancellationToken);
        var current = CurrentTarget(scope, target);
        var bound = Bindings(scope, target.Id).Select(binding => binding.DefinitionId);
        var definitions = Definitions(scope).AsNoTracking().Where(definition =>
            definition.Status == CanonicalTagStatus.Active && definition.Revision > 0 && definition.Revision < long.MaxValue &&
            !bound.Contains(definition.Id) && current.Any());
        if (searchText.Length > 0)
        {
            var prefix = CanonicalTagResolver.NormalizeTag(searchText);
            definitions = prefix.Length == 0
                ? definitions.Where(_ => false)
                : definitions.Where(definition => definition.NormalizedName.StartsWith(prefix));
        }

        var rows = await definitions.OrderBy(definition => definition.NormalizedName).ThenBy(definition => definition.Id)
            .Skip(offset).Take(limit + 1)
            .Select(definition => new MemoryCanonicalTagCandidate(definition.Id, definition.CanonicalName, definition.Revision))
            .ToArrayAsync(cancellationToken);
        if (rows.Length == 0 && !await current.AnyAsync(cancellationToken)) throw Unavailable();
        return new(target.Id, target.ProjectId, target.Version, offset, rows.Length > limit, rows.Take(limit).ToArray());
    }

    public async Task<MemoryCanonicalTagAssignmentReceipt> AssignAsync(
        MemoryCanonicalTagTargetKind kind, MemoryCanonicalTagAssignmentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = RequireAuthority(kind, request.ProjectId, request.TargetId, write: true);
        if (request.DefinitionId == Guid.Empty || request.ExpectedTargetVersion <= 0 || request.ExpectedDefinitionRevision <= 0 ||
            !SkillCanonicalTagAssignmentService.IsValidRequestId(request.RequestId))
            throw new ArgumentException("A valid canonical tag assignment is required.");
        await maintenanceCoordinator.EnsureWriteAllowedAsync("memory_canonical_tag_assignment", cancellationToken);

        var projectKey = ProjectContext.IdentityKey(scope.ProjectId);
        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!transaction.OwnsTransaction)
            throw new InvalidOperationException("Canonical tag assignment requires its own transaction.");

        await CanonicalTagMutationAuthority.LockAsync(dbContext, scope.TenantId, scope.ProjectId, cancellationToken);
        if (!await dbContext.LockMemoryCanonicalTagTargetAsync(
                request.TargetId, scope.TenantId, scope.OwnerUserId, scope.ProjectId, cancellationToken))
            throw Unavailable();
        // Recheck lifecycle and identity after any concurrent update or move has completed.
        var target = await ReadTargetAsync(scope, request.TargetId, cancellationToken);
        var definition = await Definitions(scope).AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == request.DefinitionId, cancellationToken) ?? throw Unavailable();
        var original = await dbContext.MemoryCanonicalTagAssignmentAudits.AsNoTracking().SingleOrDefaultAsync(row =>
            row.TenantId == scope.TenantId && row.ActorUserId == scope.OwnerUserId && row.ProjectKey == projectKey &&
            row.RequestId == request.RequestId, cancellationToken);
        if (original is not null)
        {
            if (original.ResourceType != scope.ResourceType || original.TargetId != request.TargetId ||
                original.TargetVersion != request.ExpectedTargetVersion || original.DefinitionId != request.DefinitionId ||
                original.PreviousDefinitionRevision != request.ExpectedDefinitionRevision)
                throw new MemoryCanonicalTagAssignmentConflictException(MemoryCanonicalTagAssignmentConflicts.RequestIdentityMismatch);

            await transaction.CommitAsync(cancellationToken);
            return ToReceipt(original, replayed: true);
        }

        if (target.Version != request.ExpectedTargetVersion)
            throw new MemoryCanonicalTagAssignmentConflictException(MemoryCanonicalTagAssignmentConflicts.TargetObservationChanged);
        if (definition.Revision != request.ExpectedDefinitionRevision)
            throw new MemoryCanonicalTagAssignmentConflictException(
                MemoryCanonicalTagAssignmentConflicts.StaleDefinitionRevision, definition.Revision);
        if (definition.Status != CanonicalTagStatus.Active)
            throw new MemoryCanonicalTagAssignmentConflictException(MemoryCanonicalTagAssignmentConflicts.InactiveDefinition);
        if (definition.Revision == long.MaxValue)
            throw new MemoryCanonicalTagAssignmentConflictException(MemoryCanonicalTagAssignmentConflicts.DefinitionRevisionLimit);

        var existingStatus = await Bindings(scope, target.Id).Where(row => row.DefinitionId == definition.Id)
            .Select(row => row.Status).SingleOrDefaultAsync(cancellationToken);
        if (existingStatus is not null)
            throw new MemoryCanonicalTagAssignmentConflictException(existingStatus == "Active"
                ? MemoryCanonicalTagAssignmentConflicts.AlreadyAssigned : MemoryCanonicalTagAssignmentConflicts.HistoricalBinding);

        var now = clock.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var binding = new CanonicalTagBinding
        {
            TenantId = scope.TenantId,
            OwnerUserId = scope.OwnerUserId,
            DefinitionId = definition.Id,
            ProjectId = target.ProjectId,
            ResourceType = scope.ResourceType,
            ResourceId = target.Id.ToString("D"),
            Source = "Manual",
            Confidence = 1m,
            Status = "Active",
            CreatedAt = now,
            LastValidatedAt = now
        };
        var audit = new MemoryCanonicalTagAssignmentAudit
        {
            TenantId = scope.TenantId,
            ActorUserId = scope.OwnerUserId,
            ProjectId = target.ProjectId,
            ProjectKey = projectKey,
            ResourceType = scope.ResourceType,
            TargetId = target.Id,
            TargetVersion = target.Version,
            DefinitionId = definition.Id,
            BindingId = binding.Id,
            RequestId = request.RequestId,
            PreviousDefinitionRevision = definition.Revision,
            DefinitionRevision = definition.Revision + 1,
            AssignedAt = now
        };
        var updated = await Definitions(scope)
            .Where(row => row.Id == definition.Id && row.Revision == audit.PreviousDefinitionRevision &&
                row.Status == CanonicalTagStatus.Active)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Revision, audit.DefinitionRevision)
                .SetProperty(row => row.UpdatedAt, now), cancellationToken);
        if (updated != 1)
            throw new MemoryCanonicalTagAssignmentConflictException(MemoryCanonicalTagAssignmentConflicts.StaleDefinitionRevision);

        binding.EvidenceRef = $"memory-tag-assignment:{audit.Id:D}";
        dbContext.CanonicalTagBindings.Add(binding);
        dbContext.MemoryCanonicalTagAssignmentAudits.Add(audit);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToReceipt(audit, replayed: false);
    }

    private TargetScope RequireAuthority(MemoryCanonicalTagTargetKind kind, string? projectId, Guid? targetId, bool write)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAuthenticatedUser(actor);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        var project = SkillCanonicalTagAssignmentService.ValidateProject(projectId);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: false);
        if (write)
        {
            ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
            ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        }
        if (targetId == Guid.Empty || (kind == MemoryCanonicalTagTargetKind.Knowledge && !targetId.HasValue))
            throw new ArgumentException("A valid canonical tag target identity is required.");
        var resourceType = kind switch
        {
            MemoryCanonicalTagTargetKind.Project => "Project",
            MemoryCanonicalTagTargetKind.Knowledge => "Memory",
            _ => throw new ArgumentException("A valid canonical tag target kind is required.")
        };
        return new(actor.TenantId!.Value, actor.UserId!.Value, project, kind, resourceType, write);
    }

    private IQueryable<MemoryItem> EligibleTargets(TargetScope scope, Guid? targetId)
    {
        var rows = dbContext.MemoryItems.AsNoTracking().Where(row =>
            row.TenantId == scope.TenantId && row.OwnerUserId == scope.OwnerUserId &&
            ProjectContext.Matches(row.ProjectId, scope.ProjectId) && row.Status == MemoryStatus.Active && row.Version > 0 &&
            (!targetId.HasValue || row.Id == targetId));
        return scope.Kind == MemoryCanonicalTagTargetKind.Project
            ? rows.Where(row => row.ExternalKey == DurableMemoryGovernancePolicy.ProjectInformationExternalKey &&
                (!scope.Write || !row.IsReadOnly))
            : rows.Where(row => row.ExternalKey != DurableMemoryGovernancePolicy.ProjectInformationExternalKey &&
                !row.IsReadOnly && row.Scope != MemoryScope.User && row.MemoryType != MemoryType.Preference &&
                row.AuthorityState == MemoryAuthorityState.Current);
    }

    private async Task<TargetPin> ReadTargetAsync(TargetScope scope, Guid? targetId, CancellationToken cancellationToken)
    {
        var projectInformation = scope.Kind == MemoryCanonicalTagTargetKind.Project;
        var target = await EligibleTargets(scope, targetId)
            .Select(row => new TargetPin(row.Id, row.ProjectId, row.Version, projectInformation ? row.MetadataJson : null))
            .SingleOrDefaultAsync(cancellationToken);
        if (target is null || (projectInformation && ProjectInformationService.IsArchivedMetadata(target.MetadataJson)))
            throw Unavailable();
        return target;
    }

    private IQueryable<MemoryItem> CurrentTarget(TargetScope scope, TargetPin pin)
        => EligibleTargets(scope, pin.Id).Where(row => row.Version == pin.Version);

    private IQueryable<CanonicalTagDefinition> Definitions(TargetScope scope)
        => dbContext.CanonicalTagDefinitions.Where(row => row.TenantId == scope.TenantId && row.OwnerUserId == scope.OwnerUserId &&
            ProjectContext.Matches(row.ProjectId, scope.ProjectId));

    private IQueryable<CanonicalTagBinding> Bindings(TargetScope scope, Guid targetId)
        => dbContext.CanonicalTagBindings.AsNoTracking().Where(row => row.TenantId == scope.TenantId &&
            row.OwnerUserId == scope.OwnerUserId && ProjectContext.Matches(row.ProjectId, scope.ProjectId) &&
            row.ResourceType == scope.ResourceType && row.ResourceId == targetId.ToString("D"));

    private static void ValidatePage(int offset, int limit)
    {
        if (offset is < 0 or > 10_000 || limit is < 1 or > 50)
            throw new ArgumentException("A valid canonical tag page is required.");
    }

    private static MemoryCanonicalTagAssignmentReceipt ToReceipt(MemoryCanonicalTagAssignmentAudit audit, bool replayed)
        => new(audit.Id, audit.TargetId, audit.ProjectId, audit.TargetVersion, audit.DefinitionId, audit.BindingId,
            audit.RequestId, audit.PreviousDefinitionRevision, audit.DefinitionRevision, audit.AssignedAt, replayed);

    private static KeyNotFoundException Unavailable() => new("The canonical tag target is not available.");

    private sealed record TargetScope(
        Guid TenantId, Guid OwnerUserId, string ProjectId, MemoryCanonicalTagTargetKind Kind, string ResourceType, bool Write);
    private sealed record TargetPin(Guid Id, string ProjectId, int Version, string? MetadataJson);
}
