using System.Data;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed record ManagedFileCanonicalTagCandidate(Guid DefinitionId, string Name, long DefinitionRevision);

public sealed record ManagedFileCanonicalTagCandidatesResult(
    Guid FileId, string ProjectId, Guid FileVersionId, long ClassificationRevision, int Offset, bool HasMore,
    IReadOnlyList<ManagedFileCanonicalTagCandidate> Items);

public sealed record ManagedFileCanonicalTagAssignmentRequest(
    Guid FileId, string ProjectId, Guid FileVersionId, long ExpectedClassificationRevision,
    Guid DefinitionId, long ExpectedDefinitionRevision, string RequestId);

public sealed record ManagedFileCanonicalTagAssignmentReceipt(
    Guid ReceiptId, Guid FileId, string ProjectId, Guid FileVersionId, long ClassificationRevision, Guid DefinitionId,
    Guid BindingId, string RequestId, long PreviousDefinitionRevision, long DefinitionRevision, DateTimeOffset AssignedAt,
    bool Replayed = false);

public static class ManagedFileCanonicalTagAssignmentConflicts
{
    public const string FileObservationChanged = nameof(FileObservationChanged);
    public const string InactiveDefinition = nameof(InactiveDefinition);
    public const string StaleDefinitionRevision = nameof(StaleDefinitionRevision);
    public const string DefinitionRevisionLimit = nameof(DefinitionRevisionLimit);
    public const string AlreadyAssigned = nameof(AlreadyAssigned);
    public const string HistoricalBinding = nameof(HistoricalBinding);
    public const string RequestIdentityMismatch = nameof(RequestIdentityMismatch);
}

public sealed class ManagedFileCanonicalTagAssignmentConflictException(string code, long? definitionRevision = null) : Exception(code)
{
    public string Code { get; } = code;
    public long? DefinitionRevision { get; } = definitionRevision;
}

public interface IManagedFileCanonicalTagAssignmentService
{
    Task<ManagedFileCanonicalTagCandidatesResult> ListCandidatesAsync(
        Guid fileId, string? projectId, string? search, int offset, int limit, CancellationToken cancellationToken);
    Task<ManagedFileCanonicalTagAssignmentReceipt> AssignAsync(
        ManagedFileCanonicalTagAssignmentRequest request, CancellationToken cancellationToken);
}

internal static class ManagedFileCanonicalTagAuthority
{
    internal static IQueryable<FileVersion> Eligible(IQueryable<FileVersion> versions)
        => versions.Where(version => version.Lifecycle == FileVersionLifecycle.Ready && !version.NeedsRescan &&
            version.Classification == FileClassification.Normal && version.SearchProjectionAllowed);

    internal static async Task<bool> CanReadMetadataAsync(
        IPlatformFoundationStore foundation, ContextHubRequestActor actor, string project, Guid fileId,
        CancellationToken cancellationToken)
    {
        var result = await foundation.EvaluateAsync(project, actor.UserId?.ToString("D") ?? actor.Username,
            ["metadata"], "File", fileId.ToString("D"), cancellationToken);
        return result.Decisions.Count == 1 && result.Decisions[0].Right == "metadata" && result.Decisions[0].Allowed;
    }
}

public sealed class ManagedFileCanonicalTagAssignmentService(
    IApplicationDbContext dbContext, IRequestActorAccessor actorAccessor, IPlatformFoundationStore foundation, IClock clock)
    : IManagedFileCanonicalTagAssignmentService
{
    private const string ResourceType = "File";

    public async Task<ManagedFileCanonicalTagCandidatesResult> ListCandidatesAsync(
        Guid fileId, string? projectId, string? search, int offset, int limit, CancellationToken cancellationToken)
    {
        var (actor, project) = RequireAuthority(projectId);
        var searchText = search?.Trim() ?? string.Empty;
        if (fileId == Guid.Empty || searchText.Length > 100 || searchText.Any(char.IsControl) ||
            offset is < 0 or > 10_000 || limit is < 1 or > 50)
            throw new ArgumentException("A valid scoped file canonical tag candidate query is required.");

        var eligible = EligibleVersions(actor, project, fileId);
        var pin = await ReadPinAsync(eligible, cancellationToken) ?? throw Unavailable();
        if (!await ManagedFileCanonicalTagAuthority.CanReadMetadataAsync(foundation, actor, project, fileId, cancellationToken))
            throw Unavailable();

        var current = eligible.Where(version => version.Id == pin.Id && version.ClassificationRevision == pin.ClassificationRevision);
        var boundDefinitionIds = Bindings(actor, project, fileId).Select(binding => binding.DefinitionId);
        var definitions = Definitions(actor, project).AsNoTracking().Where(definition =>
            definition.Status == CanonicalTagStatus.Active && definition.Revision > 0 && definition.Revision < long.MaxValue &&
            !boundDefinitionIds.Contains(definition.Id) && current.Any());
        if (searchText.Length > 0)
        {
            var prefix = CanonicalTagResolver.NormalizeTag(searchText);
            definitions = prefix.Length == 0
                ? definitions.Where(_ => false)
                : definitions.Where(definition => definition.NormalizedName.StartsWith(prefix));
        }

        var rows = await definitions.OrderBy(definition => definition.NormalizedName).ThenBy(definition => definition.Id)
            .Skip(offset).Take(limit + 1)
            .Select(definition => new ManagedFileCanonicalTagCandidate(definition.Id, definition.CanonicalName, definition.Revision))
            .ToArrayAsync(cancellationToken);
        if (rows.Length == 0 && !await current.AnyAsync(cancellationToken)) throw Unavailable();
        return new(fileId, project, pin.Id, pin.ClassificationRevision, offset, rows.Length > limit, rows.Take(limit).ToArray());
    }

    public async Task<ManagedFileCanonicalTagAssignmentReceipt> AssignAsync(
        ManagedFileCanonicalTagAssignmentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (actor, project) = RequireAuthority(request.ProjectId);
        if (request.FileId == Guid.Empty || request.FileVersionId == Guid.Empty || request.DefinitionId == Guid.Empty ||
            request.ExpectedClassificationRevision <= 0 || request.ExpectedDefinitionRevision <= 0 ||
            !SkillCanonicalTagAssignmentService.IsValidRequestId(request.RequestId))
            throw new ArgumentException("A valid scoped file canonical tag assignment is required.");

        var tenantId = actor.TenantId!.Value;
        var ownerId = actor.UserId!.Value;
        var projectKey = ProjectContext.IdentityKey(project);
        var eligible = EligibleVersions(actor, project, request.FileId);
        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!transaction.OwnsTransaction)
            throw new InvalidOperationException("File tag assignment requires its own transaction.");

        try
        {
            if (!await eligible.AnyAsync(cancellationToken)) throw Unavailable();
            await CanonicalTagMutationAuthority.LockAsync(dbContext, tenantId, project, cancellationToken);
            await dbContext.AcquireSharedTransactionLockAsync($"managed-file-delete:{request.FileId:D}", cancellationToken);
            var observed = await ReadPinAsync(eligible, cancellationToken) ?? throw Unavailable();
            await dbContext.AcquireSharedTransactionLockAsync($"file-security:{observed.Id}", cancellationToken);

            // Asset/version writers may commit while this operation waits. Re-read under both locks.
            var current = await ReadPinAsync(eligible, cancellationToken) ?? throw Unavailable();
            if (current.Id != observed.Id ||
                !await ManagedFileCanonicalTagAuthority.CanReadMetadataAsync(foundation, actor, project, request.FileId, cancellationToken))
                throw Unavailable();

            var definition = await Definitions(actor, project).AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == request.DefinitionId, cancellationToken) ?? throw Unavailable();
            var original = await dbContext.ManagedFileCanonicalTagAssignmentAudits.AsNoTracking().SingleOrDefaultAsync(row =>
                row.TenantId == tenantId && row.ActorUserId == ownerId && row.ProjectKey == projectKey &&
                row.RequestId == request.RequestId, cancellationToken);
            if (original is not null)
            {
                if (original.FileId != request.FileId || original.FileVersionId != request.FileVersionId ||
                    original.ClassificationRevision != request.ExpectedClassificationRevision ||
                    original.DefinitionId != request.DefinitionId || original.PreviousDefinitionRevision != request.ExpectedDefinitionRevision)
                    throw new ManagedFileCanonicalTagAssignmentConflictException(ManagedFileCanonicalTagAssignmentConflicts.RequestIdentityMismatch);

                await transaction.CommitAsync(cancellationToken);
                return ToReceipt(original, replayed: true);
            }

            if (current.Id != request.FileVersionId || current.ClassificationRevision != request.ExpectedClassificationRevision)
                throw new ManagedFileCanonicalTagAssignmentConflictException(ManagedFileCanonicalTagAssignmentConflicts.FileObservationChanged);
            if (definition.Revision != request.ExpectedDefinitionRevision)
                throw new ManagedFileCanonicalTagAssignmentConflictException(
                    ManagedFileCanonicalTagAssignmentConflicts.StaleDefinitionRevision, definition.Revision);
            if (definition.Status != CanonicalTagStatus.Active)
                throw new ManagedFileCanonicalTagAssignmentConflictException(ManagedFileCanonicalTagAssignmentConflicts.InactiveDefinition);
            if (definition.Revision == long.MaxValue)
                throw new ManagedFileCanonicalTagAssignmentConflictException(ManagedFileCanonicalTagAssignmentConflicts.DefinitionRevisionLimit);

            var existingStatus = await Bindings(actor, project, request.FileId)
                .Where(row => row.DefinitionId == definition.Id).Select(row => row.Status).SingleOrDefaultAsync(cancellationToken);
            if (existingStatus is not null)
                throw new ManagedFileCanonicalTagAssignmentConflictException(existingStatus == "Active"
                    ? ManagedFileCanonicalTagAssignmentConflicts.AlreadyAssigned : ManagedFileCanonicalTagAssignmentConflicts.HistoricalBinding);

            var now = clock.UtcNow;
            now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
            var binding = new CanonicalTagBinding
            {
                TenantId = tenantId,
                OwnerUserId = ownerId,
                DefinitionId = definition.Id,
                ProjectId = definition.ProjectId,
                ResourceType = ResourceType,
                ResourceId = request.FileId.ToString("D"),
                Source = "Manual",
                Confidence = 1m,
                Status = "Active",
                CreatedAt = now,
                LastValidatedAt = now
            };
            var audit = new ManagedFileCanonicalTagAssignmentAudit
            {
                TenantId = tenantId,
                ActorUserId = ownerId,
                ProjectId = definition.ProjectId,
                ProjectKey = projectKey,
                FileId = request.FileId,
                FileVersionId = current.Id,
                ClassificationRevision = current.ClassificationRevision,
                DefinitionId = definition.Id,
                BindingId = binding.Id,
                RequestId = request.RequestId,
                PreviousDefinitionRevision = definition.Revision,
                DefinitionRevision = definition.Revision + 1,
                AssignedAt = now
            };
            // Retained writers also use this revision as their concurrency token.
            var updated = await Definitions(actor, project)
                .Where(row => row.Id == definition.Id && row.Revision == audit.PreviousDefinitionRevision &&
                    row.Status == CanonicalTagStatus.Active)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Revision, audit.DefinitionRevision)
                    .SetProperty(row => row.UpdatedAt, now), cancellationToken);
            if (updated != 1)
                throw new ManagedFileCanonicalTagAssignmentConflictException(ManagedFileCanonicalTagAssignmentConflicts.StaleDefinitionRevision);

            binding.EvidenceRef = $"file-tag-assignment:{audit.Id:D}";
            dbContext.CanonicalTagBindings.Add(binding);
            dbContext.ManagedFileCanonicalTagAssignmentAudits.Add(audit);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ToReceipt(audit, replayed: false);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ManagedFileCanonicalTagAssignmentConflictException(ManagedFileCanonicalTagAssignmentConflicts.StaleDefinitionRevision);
        }
    }

    private (ContextHubRequestActor Actor, string Project) RequireAuthority(string? projectId)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAuthenticatedUser(actor);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        var project = projectId?.Trim();
        if (string.IsNullOrEmpty(project) || project.Length > 200 || project.Any(char.IsControl) ||
            project == ProjectContext.AllProjectIdsSentinel || ProjectContext.IsShared(project) ||
            ProjectContext.IsUser(project) || ProjectContext.Matches(project, ProjectContext.DefaultProjectId))
            throw new ArgumentException("An explicit writable project is required for file canonical tags.");

        ActorAuthorization.EnsureProjectAllowed(actor, project, write: false);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        return (actor, project);
    }

    private IQueryable<FileVersion> EligibleVersions(ContextHubRequestActor actor, string project, Guid fileId)
    {
        var latest = dbContext.FileVersions.AsNoTracking().Where(version =>
            version.FileAssetId == fileId && version.FileAsset!.TenantId == actor.TenantId &&
            version.FileAsset.OwnerUserId == actor.UserId && version.FileAsset.State == FileAssetState.Active &&
            ProjectContext.Matches(version.FileAsset.ProjectId, project) &&
            version.Lifecycle != FileVersionLifecycle.LogicalDeleted &&
            version.VersionNumber == dbContext.FileVersions.Where(other => other.FileAssetId == fileId &&
                other.Lifecycle != FileVersionLifecycle.LogicalDeleted).Max(other => other.VersionNumber));
        return ManagedFileCanonicalTagAuthority.Eligible(latest);
    }

    private IQueryable<CanonicalTagDefinition> Definitions(ContextHubRequestActor actor, string project)
        => dbContext.CanonicalTagDefinitions.Where(definition => definition.TenantId == actor.TenantId &&
            definition.OwnerUserId == actor.UserId && ProjectContext.Matches(definition.ProjectId, project));

    private IQueryable<CanonicalTagBinding> Bindings(ContextHubRequestActor actor, string project, Guid fileId)
        => dbContext.CanonicalTagBindings.AsNoTracking().Where(binding => binding.TenantId == actor.TenantId &&
            binding.OwnerUserId == actor.UserId && ProjectContext.Matches(binding.ProjectId, project) &&
            binding.ResourceType == ResourceType && binding.ResourceId == fileId.ToString("D"));

    private static Task<FileTagPin?> ReadPinAsync(IQueryable<FileVersion> eligible, CancellationToken cancellationToken)
        => eligible.Select(version => new FileTagPin(version.Id, version.ClassificationRevision)).SingleOrDefaultAsync(cancellationToken);

    private sealed record FileTagPin(Guid Id, long ClassificationRevision);

    private static KeyNotFoundException Unavailable() => new("The file canonical tag target is not available.");

    private static ManagedFileCanonicalTagAssignmentReceipt ToReceipt(ManagedFileCanonicalTagAssignmentAudit audit, bool replayed)
        => new(audit.Id, audit.FileId, audit.ProjectId, audit.FileVersionId, audit.ClassificationRevision, audit.DefinitionId,
            audit.BindingId, audit.RequestId, audit.PreviousDefinitionRevision, audit.DefinitionRevision, audit.AssignedAt, replayed);
}
