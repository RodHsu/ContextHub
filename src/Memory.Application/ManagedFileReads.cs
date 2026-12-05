using System.Linq.Expressions;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed record ManagedFileMetadataPage(
    IReadOnlyList<ManagedFileInventoryResult> Items,
    int Limit,
    int Offset,
    bool HasMore);

public sealed record ManagedFileParentPage(
    Guid FileId, string ProjectId, int Limit, int Offset, bool HasMore, IReadOnlyList<Guid> ParentFileIds);

public sealed record ManagedFileNameSearchRequest(string ProjectId, string Name, int Limit = 25, int Offset = 0)
{
    public const int MaxNameLength = 250;
}

public sealed record ManagedFileCanonicalTag(Guid BindingId, Guid TagId, string Name, long TagRevision);

public sealed record ManagedFileCanonicalTagPage(
    Guid FileId, string ProjectId, int Offset, bool HasMore, IReadOnlyList<ManagedFileCanonicalTag> Items);

public sealed record ManagedFileQuarantineReviewResult(
    Guid FileId, Guid FileVersionId, string ProjectId, long ClassificationRevision, bool NeedsRescan, bool ApprovedRescanPending);

public sealed record ManagedFileSecurityFinding(SecurityFindingCategory Category, SecurityFindingSeverity Severity,
    SecurityFindingDisposition Disposition, DateTimeOffset DetectedAt);

public sealed record ManagedFileSecurityFindingsPage(Guid FileId, Guid FileVersionId, string ProjectId,
    long ClassificationRevision, int Offset, bool HasMore, IReadOnlyList<ManagedFileSecurityFinding> Items);

/// <summary>
/// Counts the latest visible version of each active file. The status counts can overlap.
/// Initial pending means integrity verified with no recorded assessment. A failed assessment contributes to NeedsRescan.
/// </summary>
public sealed record ManagedFileDlpSummary(
    long VisibleLatestVersions,
    long Quarantined,
    long NeedsRescan,
    long InitialPending);

public interface IManagedFileReadService
{
    Task<ManagedFileMetadataPage> ListAsync(string projectId, int limit, int offset, CancellationToken cancellationToken);
    Task<ManagedFileMetadataPage> SearchByNameAsync(ManagedFileNameSearchRequest request, CancellationToken cancellationToken);
    Task<ManagedFileDlpSummary> GetDlpSummaryAsync(string? projectId, CancellationToken cancellationToken);
    Task<ManagedFileInventoryResult?> GetAsync(string projectId, Guid fileId, CancellationToken cancellationToken);
    Task<ManagedFileMetadataPage?> ListVersionsAsync(string projectId, Guid fileId, int limit, int offset, CancellationToken cancellationToken);
    Task<ManagedFileParentPage?> ListParentsAsync(string? projectId, Guid fileId, int limit, int offset, CancellationToken cancellationToken);
    Task<ManagedFileInventoryResult?> GetVersionAsync(string projectId, Guid fileId, Guid versionId, CancellationToken cancellationToken);
    Task<ManagedFileQuarantineReviewResult?> GetQuarantineReviewAsync(string? projectId, Guid fileId, Guid versionId, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<ManagedFileSecurityFindingsPage?> GetSecurityFindingsAsync(string? projectId, Guid fileId, Guid versionId, long? classificationRevision,
        int limit, int offset, CancellationToken cancellationToken);
    Task<ManagedFileCanonicalTagPage?> ListCanonicalTagsAsync(string? projectId, Guid fileId, int limit, int offset, CancellationToken cancellationToken);
}

/// <summary>Reads the same safe status metadata as the inventory, without granting content or audit access.</summary>
public sealed class ManagedFileReadService(
    IApplicationDbContext dbContext,
    IRequestActorAccessor actorAccessor,
    IPlatformFoundationStore foundation,
    TimeProvider? timeProvider = null) : IManagedFileReadService
{
    private const int CandidateBatchSize = 100;

    public async Task<ManagedFileDlpSummary> GetDlpSummaryAsync(string? projectId, CancellationToken cancellationToken)
    {
        var requestedProject = ProjectContext.Normalize(projectId);
        if (ProjectContext.Matches(requestedProject, ProjectContext.DefaultProjectId) ||
            requestedProject.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal))
        {
            throw new ArgumentException("An explicit project is required.", nameof(projectId));
        }

        var (actor, project) = RequireActor(requestedProject);
        var tenantId = actor.TenantId ?? throw new UnauthorizedAccessException("A tenant-scoped actor is required.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        cancellationToken = operation.Token;

        Guid? afterFileId = null;
        long visible = 0, quarantined = 0, needsRescan = 0, initialPending = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = await DlpSummaryBatch(actor, project, tenantId, afterFileId).ToArrayAsync(cancellationToken);
            foreach (var version in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await CanReadMetadataAsync(actor, project, version.FileAssetId, cancellationToken)) continue;

                visible++;
                if (version.Classification == FileClassification.Quarantined) quarantined++;
                if (version.NeedsRescan) needsRescan++;
                if (version.Lifecycle == FileVersionLifecycle.IntegrityVerified && version.LastScanAt is null) initialPending++;
            }

            if (batch.Length < CandidateBatchSize) break;
            afterFileId = batch[^1].FileAssetId;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new(visible, quarantined, needsRescan, initialPending);
    }

    public Task<ManagedFileMetadataPage> ListAsync(string projectId, int limit, int offset, CancellationToken cancellationToken)
        => ReadInventoryPageAsync(projectId, limit, offset, nameKey: null, cancellationToken);

    public Task<ManagedFileMetadataPage> SearchByNameAsync(ManagedFileNameSearchRequest request, CancellationToken cancellationToken)
    {
        var project = request.ProjectId?.Trim();
        if (string.IsNullOrEmpty(project) || ProjectContext.Matches(project, ProjectContext.DefaultProjectId) ||
            project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal) || project.Contains('\0'))
        {
            throw new ArgumentException("An explicit project is required.", nameof(request.ProjectId));
        }

        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > ManagedFileNameSearchRequest.MaxNameLength || name.Contains('\0'))
        {
            throw new ArgumentException("A file name search term between 1 and 250 characters is required.", nameof(request.Name));
        }

        return ReadInventoryPageAsync(project, request.Limit, request.Offset, ProjectContext.IdentityKey(name), cancellationToken);
    }

    private async Task<ManagedFileMetadataPage> ReadInventoryPageAsync(string projectId, int limit, int offset, string? nameKey,
        CancellationToken cancellationToken)
    {
        // Match the existing Dashboard client window; cancellation never becomes a partial/empty page.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        cancellationToken = operation.Token;
        var (actor, project) = RequireActor(projectId);
        var pageLimit = Math.Clamp(limit, 1, 100);
        var pageOffset = Math.Max(0, offset);
        var results = new List<ManagedFileInventoryResult>(pageLimit + 1);
        var visible = 0;
        var candidateOffset = 0;
        var candidates = Assets(actor, project);
        if (nameKey is not null)
        {
            // Apply the same database-mapped Unicode case fold to the literal term and display name.
            candidates = candidates.Where(asset => ProjectContext.IdentityKey(asset.LogicalFileName).Contains(nameKey));
        }
        while (results.Count <= pageLimit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ids = await candidates
                .Where(asset => asset.Versions.Any(version => version.Lifecycle != FileVersionLifecycle.LogicalDeleted))
                .OrderByDescending(asset => asset.UpdatedAt).ThenBy(asset => asset.Id)
                .Skip(candidateOffset).Take(CandidateBatchSize)
                .Select(asset => asset.Id).ToArrayAsync(cancellationToken);
            if (ids.Length == 0) break;
            // Project scalar counts rather than loading all versions, relations or findings.
            var latest = await LatestMetadata(actor, project, ids, nameKey).ToArrayAsync(cancellationToken);
            var byAsset = latest.ToDictionary(row => row.FileId);
            foreach (var id in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!byAsset.TryGetValue(id, out var row) || !await CanReadMetadataAsync(actor, project, id, cancellationToken)) continue;
                if (visible++ < pageOffset) continue;
                results.Add(row);
                if (results.Count > pageLimit) break;
            }
            if (ids.Length < CandidateBatchSize) break;
            candidateOffset = checked(candidateOffset + ids.Length);
        }
        return Page(results, pageLimit, pageOffset);
    }

    public async Task<ManagedFileInventoryResult?> GetAsync(string projectId, Guid fileId, CancellationToken cancellationToken)
    {
        // Match the existing Dashboard client window; cancellation never becomes a partial/empty page.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        cancellationToken = operation.Token;
        var (actor, project) = RequireActor(projectId);
        if (!await IsVisibleAsync(actor, project, fileId, cancellationToken)) return null;
        return await Versions(actor, project).Where(version => version.FileAssetId == fileId)
            .OrderByDescending(version => version.VersionNumber).ThenBy(version => version.Id)
            .Select(MetadataProjection).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<ManagedFileMetadataPage?> ListVersionsAsync(string projectId, Guid fileId, int limit, int offset, CancellationToken cancellationToken)
    {
        // Match the existing Dashboard client window; cancellation never becomes a partial/empty page.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        cancellationToken = operation.Token;
        var (actor, project) = RequireActor(projectId);
        if (!await IsVisibleAsync(actor, project, fileId, cancellationToken)) return null;
        var pageLimit = Math.Clamp(limit, 1, 100);
        var pageOffset = Math.Max(0, offset);
        var rows = new List<ManagedFileInventoryResult>(pageLimit + 1);
        // Even the look-ahead query stays at <=100 candidate rows.
        while (rows.Count <= pageLimit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var take = Math.Min(CandidateBatchSize, pageLimit + 1 - rows.Count);
            var batch = await Versions(actor, project).Where(version => version.FileAssetId == fileId)
                .OrderByDescending(version => version.VersionNumber).ThenBy(version => version.Id)
                .Skip(checked(pageOffset + rows.Count)).Take(take)
                .Select(MetadataProjection).ToArrayAsync(cancellationToken);
            rows.AddRange(batch);
            if (batch.Length < take) break;
        }
        return Page(rows, pageLimit, pageOffset);
    }

    public async Task<ManagedFileInventoryResult?> GetVersionAsync(string projectId, Guid fileId, Guid versionId, CancellationToken cancellationToken)
    {
        // Match the existing Dashboard client window; cancellation never becomes a partial/empty page.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        cancellationToken = operation.Token;
        var (actor, project) = RequireActor(projectId);
        if (!await IsVisibleAsync(actor, project, fileId, cancellationToken)) return null;
        return await Versions(actor, project)
            .Where(version => version.FileAssetId == fileId && version.Id == versionId)
            .Select(MetadataProjection).SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<ManagedFileParentPage?> ListParentsAsync(string? projectId, Guid fileId, int limit, int offset,
        CancellationToken cancellationToken)
    {
        var project = projectId?.Trim();
        if (string.IsNullOrEmpty(project) || ProjectContext.Matches(project, ProjectContext.DefaultProjectId) ||
            project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal) || project.Contains('\0'))
            throw new ArgumentException("An explicit project is required.", nameof(projectId));

        var (actor, _) = RequireActor(project);
        if (!actor.IsAuthenticated || actor.TenantId is not Guid tenantId || tenantId == Guid.Empty ||
            actor.UserId is not Guid userId || userId == Guid.Empty)
            throw new UnauthorizedAccessException("An active tenant user is required.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        cancellationToken = deadline.Token;
        var activeFiles = Assets(actor, project).Where(asset => asset.TenantId == tenantId &&
            asset.State == FileAssetState.Active && asset.DeletedAt == null &&
            asset.Versions.Any(version => version.Lifecycle != FileVersionLifecycle.LogicalDeleted));
        var child = await activeFiles.Where(asset => asset.Id == fileId && asset.OwnerUserId != Guid.Empty)
            .Select(asset => new { asset.OwnerUserId, asset.ProjectId }).SingleOrDefaultAsync(cancellationToken);
        if (child?.OwnerUserId is not Guid ownerId || !await CanReadMetadataAsync(actor, project, fileId, cancellationToken))
            return null;

        var pageLimit = Math.Clamp(limit, 1, 100);
        var pageOffset = Math.Max(0, offset);
        var result = new List<Guid>(pageLimit + 1);
        var seen = new HashSet<Guid>();
        var visible = 0;
        Guid? cursor = null;
        var relations = dbContext.FileRelations.AsNoTracking().Where(relation => relation.FileAssetId == fileId &&
            relation.Kind == FileRelationKind.ParentFile && ProjectContext.Matches(relation.TargetProjectId, project));
        while (result.Count <= pageLimit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = cursor is Guid after ? relations.Where(relation => relation.Id.CompareTo(after) > 0) : relations;
            var batch = await page.OrderBy(relation => relation.Id).Take(CandidateBatchSize)
                .Select(relation => new { relation.Id, relation.TargetId }).ToArrayAsync(cancellationToken);
            var targetIds = new List<Guid>(batch.Length);
            foreach (var relation in batch)
            {
                if (Guid.TryParseExact(relation.TargetId, "D", out var id) && id != Guid.Empty && id != fileId && seen.Add(id))
                    targetIds.Add(id);
            }
            if (targetIds.Count != 0)
            {
                var inScope = (await activeFiles.Where(asset => asset.OwnerUserId == ownerId && targetIds.Contains(asset.Id))
                    .Select(asset => asset.Id).ToArrayAsync(cancellationToken)).ToHashSet();
                foreach (var id in targetIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!inScope.Contains(id) || !await CanReadMetadataAsync(actor, project, id, cancellationToken)) continue;
                    if (visible++ < pageOffset) continue;
                    result.Add(id);
                    if (result.Count > pageLimit) break;
                }
            }
            if (batch.Length < CandidateBatchSize) break;
            cursor = batch[^1].Id;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(fileId, child.ProjectId!, pageLimit, pageOffset, result.Count > pageLimit, result.Take(pageLimit).ToArray());
    }

    public async Task<ManagedFileQuarantineReviewResult?> GetQuarantineReviewAsync(string? projectId, Guid fileId, Guid versionId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.SecurityManage);
        if (actor.TenantId == Guid.Empty || actor.UserId == Guid.Empty)
            throw new UnauthorizedAccessException("An active tenant user is required.");

        var project = projectId?.Trim();
        if (string.IsNullOrWhiteSpace(project) || ProjectContext.Matches(project, ProjectContext.AllProjectIdsSentinel))
            throw new ArgumentException("An explicit project is required.", nameof(projectId));

        try { ActorAuthorization.EnsureProjectAllowed(actor, project, write: false); }
        catch (UnauthorizedAccessException) { return null; }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        if (fileId == Guid.Empty || versionId == Guid.Empty || !await IsVisibleAsync(actor, project, fileId, deadline.Token))
            return null;

        var result = await QuarantineReview(actor, project, fileId, versionId).SingleOrDefaultAsync(deadline.Token);
        deadline.Token.ThrowIfCancellationRequested();
        return result;
    }

    private IQueryable<ManagedFileQuarantineReviewResult> QuarantineReview(ContextHubRequestActor actor, string project, Guid fileId, Guid versionId)
    {
        var approvals = ManagedFileQuarantineRescanApproval.Records(dbContext.FileAccessEvents, actor.TenantId, fileId, versionId)
            .Where(approval => ProjectContext.Matches(approval.ProjectId, project));
        // Correlate the approval with the classification revision from the same database snapshot.
        return Versions(actor, project)
            .Where(version => version.FileAssetId == fileId && version.Id == versionId &&
                version.Classification == FileClassification.Quarantined && version.Lifecycle == FileVersionLifecycle.Quarantined)
            .Select(version => new ManagedFileQuarantineReviewResult(
                version.FileAssetId, version.Id, version.FileAsset!.ProjectId!, version.ClassificationRevision, version.NeedsRescan,
                version.NeedsRescan && approvals.Any(approval =>
                    approval.ReasonCode == ManagedFileQuarantineRescanApproval.ReasonPrefix + version.ClassificationRevision.ToString())));
    }

    public async Task<ManagedFileSecurityFindingsPage?> GetSecurityFindingsAsync(string? projectId, Guid fileId, Guid versionId,
        long? classificationRevision, int limit, int offset, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.SecurityManage);
        if (actor.TenantId == Guid.Empty || actor.UserId == Guid.Empty)
            throw new UnauthorizedAccessException("An active tenant user is required.");

        var project = projectId?.Trim();
        if (string.IsNullOrWhiteSpace(project) || project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal) ||
            ProjectContext.Matches(project, ProjectContext.DefaultProjectId) || project.Contains('\0') ||
            classificationRevision is null or < 1 || limit is < 1 or > 100 || offset is < 0 or > 10_000)
            throw new ArgumentException("An explicit project, current classification revision and valid page are required.");

        try { ActorAuthorization.EnsureProjectAllowed(actor, project, write: false); }
        catch (UnauthorizedAccessException) { return null; }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        if (fileId == Guid.Empty || versionId == Guid.Empty || !await IsVisibleAsync(actor, project, fileId, deadline.Token))
            return null;

        var result = await SecurityFindingsSnapshotQuery(actor, project, fileId, versionId, classificationRevision.Value, limit, offset)
            .SingleOrDefaultAsync(deadline.Token);
        deadline.Token.ThrowIfCancellationRequested();
        return result is null ? null : new(fileId, versionId, result.ProjectId, result.ClassificationRevision, offset,
            result.Items.Length > limit, result.Items.Take(limit).ToArray());
    }

    private sealed record SecurityFindingsSnapshot(string ProjectId, long ClassificationRevision, ManagedFileSecurityFinding[] Items);

    private IQueryable<SecurityFindingsSnapshot> SecurityFindingsSnapshotQuery(ContextHubRequestActor actor, string project,
        Guid fileId, Guid versionId, long classificationRevision, int limit, int offset)
        // A single statement reads the version fence and the bounded page from the same snapshot.
        => Versions(actor, project)
            .Where(version => version.FileAssetId == fileId && version.Id == versionId &&
                version.ClassificationRevision == classificationRevision)
            .Select(version => new SecurityFindingsSnapshot(version.FileAsset!.ProjectId!, version.ClassificationRevision,
                version.Findings.Where(finding => finding.FileVersionId == versionId)
                    .OrderByDescending(finding => finding.DetectedAt).ThenBy(finding => finding.Id)
                    .Skip(offset).Take(limit + 1)
                    .Select(finding => new ManagedFileSecurityFinding(finding.Category, finding.Severity, finding.Disposition, finding.DetectedAt))
                    .ToArray()));

    public async Task<ManagedFileCanonicalTagPage?> ListCanonicalTagsAsync(string? projectId, Guid fileId, int limit, int offset,
        CancellationToken cancellationToken)
    {
        var requestedProject = projectId?.Trim();
        if (string.IsNullOrEmpty(requestedProject) || requestedProject.Length > 200 || requestedProject.Any(char.IsControl) ||
            requestedProject == ProjectContext.AllProjectIdsSentinel ||
            ProjectContext.Matches(requestedProject, ProjectContext.DefaultProjectId) ||
            fileId == Guid.Empty || limit is < 1 or > 100 || offset is < 0 or > 10_000)
            throw new ArgumentException("A file ID, explicit project and bounded pagination are required.");

        var (actor, project) = RequireActor(requestedProject);
        ActorAuthorization.EnsureAuthenticatedUser(actor);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        cancellationToken = operation.Token;

        var eligible = ManagedFileCanonicalTagAuthority.Eligible(LatestVersions(actor, project).Where(version =>
            version.FileAssetId == fileId && version.FileAsset!.TenantId == actor.TenantId && version.FileAsset.OwnerUserId == actor.UserId));
        if (!await eligible.AnyAsync(cancellationToken) || !await CanReadMetadataAsync(actor, project, fileId, cancellationToken))
            return null;

        var resourceId = fileId.ToString("D");
        var bindings = dbContext.CanonicalTagBindings.AsNoTracking().Where(binding =>
            binding.TenantId == actor.TenantId && binding.OwnerUserId == actor.UserId &&
            ProjectContext.Matches(binding.ProjectId, project) && binding.ResourceType == "File" &&
            binding.ResourceId == resourceId && binding.Status == "Active");
        var definitions = dbContext.CanonicalTagDefinitions.AsNoTracking().Where(definition =>
            definition.TenantId == actor.TenantId && definition.OwnerUserId == actor.UserId &&
            ProjectContext.Matches(definition.ProjectId, project) && definition.Status == CanonicalTagStatus.Active);
        // Recheck the current file version in the binding query after the metadata authorization read.
        var rows = await (from binding in bindings
                          join definition in definitions on binding.DefinitionId equals definition.Id
                          where eligible.Any()
                          orderby definition.NormalizedName, definition.Id, binding.Id
                          select new ManagedFileCanonicalTag(binding.Id, definition.Id, definition.CanonicalName, definition.Revision))
            .Skip(offset).Take(limit + 1).ToArrayAsync(cancellationToken);
        return new(fileId, project, offset, rows.Length > limit, rows.Take(limit).ToArray());
    }

    private (ContextHubRequestActor Actor, string Project) RequireActor(string projectId)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        var project = ProjectContext.Normalize(projectId);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: false);
        return (actor, project);
    }

    private IQueryable<FileAsset> Assets(ContextHubRequestActor actor, string project)
    {
        var query = dbContext.FileAssets.AsNoTracking()
            .Where(asset => ProjectContext.Matches(asset.ProjectId, project) && asset.State != FileAssetState.LogicalDeleted);
        if (!actor.HasUser) return query;
        return actor.IsServiceActor || actor.IsAdmin
            ? query.Where(asset => asset.TenantId == actor.TenantId)
            : query.Where(asset => asset.TenantId == actor.TenantId && asset.OwnerUserId == actor.UserId);
    }

    private IQueryable<FileVersion> Versions(ContextHubRequestActor actor, string project)
        => from version in dbContext.FileVersions.AsNoTracking()
           join asset in Assets(actor, project) on version.FileAssetId equals asset.Id
           where version.Lifecycle != FileVersionLifecycle.LogicalDeleted
           select version;

    private IQueryable<FileVersion> LatestVersions(ContextHubRequestActor actor, string project)
        => Versions(actor, project)
            .Where(version => version.VersionNumber ==
                dbContext.FileVersions.Where(other => other.FileAssetId == version.FileAssetId &&
                    other.Lifecycle != FileVersionLifecycle.LogicalDeleted).Max(other => other.VersionNumber));

    private IQueryable<DlpSummaryCandidate> DlpSummaryBatch(ContextHubRequestActor actor, string project, Guid tenantId, Guid? afterFileId)
    {
        var versions = LatestVersions(actor, project).Where(version => version.FileAsset!.TenantId == tenantId);
        if (afterFileId is Guid after)
        {
            versions = versions.Where(version => version.FileAssetId.CompareTo(after) > 0);
        }
        return versions.OrderBy(version => version.FileAssetId).Take(CandidateBatchSize)
            .Select(version => new DlpSummaryCandidate(version.FileAssetId, version.Lifecycle, version.Classification,
                version.NeedsRescan, version.LastScanAt));
    }

    private sealed record DlpSummaryCandidate(Guid FileAssetId, FileVersionLifecycle Lifecycle, FileClassification Classification,
        bool NeedsRescan, DateTimeOffset? LastScanAt);

    private IQueryable<ManagedFileInventoryResult> LatestMetadata(ContextHubRequestActor actor, string project, Guid[] ids, string? nameKey)
    {
        var versions = LatestVersions(actor, project).Where(version => ids.Contains(version.FileAssetId));
        if (nameKey is not null)
            versions = versions.Where(version => ProjectContext.IdentityKey(version.FileAsset!.LogicalFileName).Contains(nameKey));
        return versions.Select(MetadataProjection);
    }

    private async Task<bool> IsVisibleAsync(ContextHubRequestActor actor, string project, Guid fileId, CancellationToken cancellationToken)
        => await Assets(actor, project).AnyAsync(asset => asset.Id == fileId && asset.Versions.Any(version => version.Lifecycle != FileVersionLifecycle.LogicalDeleted), cancellationToken) &&
           await CanReadMetadataAsync(actor, project, fileId, cancellationToken);

    private Task<bool> CanReadMetadataAsync(ContextHubRequestActor actor, string project, Guid fileId, CancellationToken cancellationToken)
        => ManagedFileCanonicalTagAuthority.CanReadMetadataAsync(foundation, actor, project, fileId, cancellationToken);

    private static ManagedFileMetadataPage Page(List<ManagedFileInventoryResult> rows, int limit, int offset)
        => new(rows.Take(limit).ToArray(), limit, offset, rows.Count > limit);

    private static readonly Expression<Func<FileVersion, ManagedFileInventoryResult>> MetadataProjection = version =>
        new ManagedFileInventoryResult(
            version.FileAssetId, version.Id, version.FileAsset!.LogicalFileName, version.FileAsset.ProjectId!,
            version.FileAsset.State, version.VersionNumber, version.Lifecycle, version.Classification,
            version.ClassificationRevision, version.NeedsRescan, version.LastScanAt,
            version.Findings.Count(finding => finding.Disposition == SecurityFindingDisposition.Open || finding.Disposition == SecurityFindingDisposition.Confirmed),
            (SecurityFindingSeverity?)version.Findings
                .Where(finding => finding.Disposition == SecurityFindingDisposition.Open || finding.Disposition == SecurityFindingDisposition.Confirmed)
                .Max(finding => finding.Severity == SecurityFindingSeverity.Critical ? (int?)4
                    : finding.Severity == SecurityFindingSeverity.High ? 3
                    : finding.Severity == SecurityFindingSeverity.Medium ? 2
                    : finding.Severity == SecurityFindingSeverity.Low ? 1 : 0),
            version.FileAsset.Relations.Count(relation => relation.Kind != FileRelationKind.ParentFile), version.UpdatedAt);
}
