using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Memory.Application;

public enum ManagedFileCreateIntent
{
    Detect,
    CreateNewFile,
    CreateNewVersion,
    CreateSeparateLogicalFile
}

public enum ManagedFileCreateOutcome
{
    Created,
    ExactDuplicate,
    PossibleExistingFile,
    RequiresSemanticPurposeDecision
}

public sealed record CreateManagedFileRequest(
    Guid ManagedObjectId,
    string FileName,
    string ContentType,
    string Purpose,
    string IdempotencyKey,
    string? ProjectId = null,
    ManagedFileCreateIntent Intent = ManagedFileCreateIntent.Detect,
    Guid? ExistingFileId = null,
    bool SemanticPurposeConfirmed = false);

public sealed record ManagedFileCreateResult(
    ManagedFileCreateOutcome Outcome,
    Guid? FileId,
    Guid? FileVersionId,
    int? VersionNumber,
    FileClassification? Classification,
    FileVersionLifecycle? Lifecycle,
    IReadOnlyList<Guid> CandidateFileIds,
    bool BinaryReused);

public sealed record ConfirmManagedFileReuseRequest(
    string ProjectId, Guid SourceFileId, Guid SourceFileVersionId, long ExpectedClassificationRevision,
    string PlaintextSha256, long PlaintextLength, string FileName, string Purpose, string IdempotencyKey);

public sealed record ManagedFileReuseReceipt(
    Guid FileId, Guid FileVersionId, Guid SourceFileId, Guid SourceFileVersionId, DateTimeOffset CreatedAt, bool Replayed = false);

public sealed class ManagedFileReuseConflictException(string code) : InvalidOperationException(code)
{
    public string Code { get; } = code;
}

public sealed record FileSecurityFindingDraft(
    string ScannerRuleId,
    SecurityFindingCategory Category,
    SecurityFindingSeverity Severity,
    decimal Confidence,
    string ScannerVersion,
    string EvidenceHash,
    string RedactedEvidence = "");

public sealed record FileSecurityAssessment(
    bool ScannerAvailable,
    bool ParserSupported,
    string ScannerSetVersion,
    string SecurityPolicyVersion,
    IReadOnlyList<FileSecurityFindingDraft> Findings,
    long? ExpectedClassificationRevision = null,
    IReadOnlyList<string>? CompletedScannerRuleIds = null);

internal sealed record ManagedFileScanTarget(
    Guid TenantId, Guid OwnerUserId, string ProjectId, Guid FileId, Guid FileVersionId, long ClassificationRevision);

internal sealed record ManagedFileScanInput(ManagedFileScanTarget Target, string ScannerSetVersion, string SecurityPolicyVersion);

public sealed record FileOperationDecision(bool Allowed, string ReasonCode, FileClassification Classification, long ClassificationRevision);
public sealed record ManagedFileSearchResult(Guid FileId, Guid FileVersionId, string FileName, string ProjectId, FileClassification Classification, string Snippet);
public sealed record ManagedFileInventoryResult(
    Guid FileId,
    Guid FileVersionId,
    string FileName,
    string ProjectId,
    FileAssetState State,
    int VersionNumber,
    FileVersionLifecycle Lifecycle,
    FileClassification Classification,
    long ClassificationRevision,
    bool NeedsRescan,
    DateTimeOffset? LastScanAt,
    int OpenSecurityFindings,
    SecurityFindingSeverity? HighestOpenSeverity,
    int RelationCount,
    DateTimeOffset UpdatedAt);

public sealed record CreateFileRepresentationRequest(
    Guid FileVersionId,
    FileRepresentationKind Kind,
    string ContentHash,
    FileClassification Classification,
    Guid? ManagedObjectId = null);

public sealed record QuarantineReleaseRequest(Guid FileVersionId, string Reason, string ExternalApprovalReference, long ExpectedClassificationRevision);

public sealed record QuarantineReleaseResult(bool StartedRescan, bool RequiresExternalApproval, long ClassificationRevision, FileVersionLifecycle Lifecycle);

public sealed class FileClassificationConflictException()
    : DbUpdateConcurrencyException("Classification revision conflict; reload before retrying.");

public sealed class FileQuarantineReleaseConflictException(string message) : InvalidOperationException(message);

public sealed class FileSecurityAssessmentConflictException(string message) : InvalidOperationException(message);

public sealed class InvalidFileSecurityAssessmentException(string message, Exception innerException)
    : InvalidOperationException(message, innerException);

public sealed record FileDeleteTarget(string ProjectId, Guid LatestVersionId, long ClassificationRevision);

public sealed record FileDeleteRequest(
    Guid FileId,
    string Reason,
    string RequestId,
    FileDeleteTarget? Target = null);

public sealed record FileDeleteResult(bool RequiresUserDecision, FileDeletionState State, IReadOnlyList<FileDeletionRecord> Records)
{
    public string? RequestId { get; init; }
}

public sealed class FileDeleteConflictException() : DbUpdateConcurrencyException("The file changed before deletion could be recorded.");

public interface IHighAssuranceApprovalVerifier
{
    Task<bool> VerifyAsync(string actorId, string approvalReference, string purpose, CancellationToken cancellationToken);
}

public sealed class DenyHighAssuranceApprovalVerifier : IHighAssuranceApprovalVerifier
{
    public Task<bool> VerifyAsync(string actorId, string approvalReference, string purpose, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(false);
    }
}

public interface IManagedFileService
{
    Task<ManagedFileCreateResult> CreateAsync(CreateManagedFileRequest request, CancellationToken cancellationToken);
    Task<ManagedFileReuseReceipt> ConfirmReuseAsync(ConfirmManagedFileReuseRequest request, CancellationToken cancellationToken);
    Task<FileVersion> ApplySecurityAssessmentAsync(Guid fileVersionId, FileSecurityAssessment assessment, CancellationToken cancellationToken);
    Task<FileOperationDecision> AuthorizeOperationAsync(Guid fileVersionId, FileOperation operation, string purpose, CancellationToken cancellationToken);
    Task<FileRepresentation> AddRepresentationAsync(CreateFileRepresentationRequest request, CancellationToken cancellationToken);
    Task<QuarantineReleaseResult> RequestQuarantineReleaseAsync(QuarantineReleaseRequest request, CancellationToken cancellationToken);
    Task<FileDeleteResult> RequestDeleteAsync(FileDeleteRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<ManagedFileInventoryResult>> ListAsync(string projectId, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<ManagedFileSearchResult>> SearchAsync(string projectId, string query, int limit, CancellationToken cancellationToken);
}

public sealed class ManagedFileService(
    IApplicationDbContext dbContext,
    IRequestActorAccessor actorAccessor,
    IClock clock,
    IPlatformFoundationStore foundation,
    IHighAssuranceApprovalVerifier approvalVerifier,
    IOptions<ManagedFileScanPolicyOptions>? scanPolicyOptions = null) : IManagedFileService
{
    public Task<ManagedFileReuseReceipt> ConfirmReuseAsync(ConfirmManagedFileReuseRequest request, CancellationToken cancellationToken)
    {
        const string receiptPrefix = "SemanticReuse:v1:";
        var actor = RequireActor(SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        var project = RequireText(request.ProjectId, nameof(request.ProjectId), 512);
        var fileName = RequireText(request.FileName, nameof(request.FileName), 512);
        var normalizedName = NormalizeFileName(fileName);
        var purpose = RequireText(request.Purpose, nameof(request.Purpose), 200);
        var key = RequireText(request.IdempotencyKey, nameof(request.IdempotencyKey), 200);
        var digest = RequireText(request.PlaintextSha256, nameof(request.PlaintextSha256), 64).ToLowerInvariant();
        if (ProjectContext.Matches(project, ProjectContext.DefaultProjectId) || ProjectContext.IsShared(project) ||
            ProjectContext.IsUser(project) || project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal) ||
            project.Any(char.IsControl) || fileName.Any(char.IsControl) || purpose.Any(char.IsControl) ||
            key.Any(char.IsControl) || request.SourceFileId == Guid.Empty || request.SourceFileVersionId == Guid.Empty ||
            request.ExpectedClassificationRevision < 1 || digest.Length != 64 || !digest.All(Uri.IsHexDigit) ||
            request.PlaintextLength < 1 || normalizedName.Length == 0)
            throw new ArgumentException("Valid scoped content identity, a distinct logical filename, and purpose are required.");

        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        var projectKey = ProjectContext.IdentityKey(project);
        var actorId = ActorId(actor);
        var receiptScope = JsonSerializer.Serialize(new { Kind = receiptPrefix, actor.TenantId, actor.UserId, Project = projectKey, Key = key });
        var receiptId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(receiptScope)).AsSpan(0, 16));
        var reason = receiptPrefix + Hash(JsonSerializer.Serialize(new
        {
            request.SourceFileId,
            request.SourceFileVersionId,
            request.ExpectedClassificationRevision,
            Digest = digest,
            request.PlaintextLength,
            FileName = fileName,
            Purpose = purpose
        }));

        return dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await dbContext.AcquireTransactionLockAsync($"managed-file-reuse-request:{receiptId:D}", ct);
            await dbContext.AcquireTransactionLockAsync($"managed-file:{actor.TenantId}:{actor.UserId}:{projectKey}:{normalizedName}", ct);
            await dbContext.AcquireTransactionLockAsync($"managed-file-delete:{request.SourceFileId:D}", ct);
            await dbContext.AcquireTransactionLockAsync($"file-security:{request.SourceFileVersionId}", ct);

            var source = await dbContext.FileVersions.AsNoTracking().Include(version => version.FileAsset)
                .SingleOrDefaultAsync(version => version.Id == request.SourceFileVersionId && version.FileAssetId == request.SourceFileId &&
                    version.FileAsset!.TenantId == actor.TenantId && version.FileAsset.OwnerUserId == actor.UserId &&
                    version.FileAsset.State == FileAssetState.Active && ProjectContext.Matches(version.FileAsset.ProjectId, project), ct);
            if (source?.FileAsset is not { } sourceAsset || sourceAsset.ProjectId is not { } sourceProject)
                throw new UnauthorizedAccessException("File reuse source is not available.");

            await ManagedObjectLifecycle.LockForAttachmentAsync(dbContext, source.ManagedObjectId, null, ct);
            await EnsureReuseMetadataAccessAsync(actorId, project, sourceAsset.Id, ct);
            ManagedObject content;
            try
            {
                content = await ManagedDownloadAuthorization.AuthorizeAsync(dbContext, foundation, actor, project,
                    source.ManagedObjectId, source.Id, purpose, ct);
            }
            catch (KeyNotFoundException)
            {
                throw new UnauthorizedAccessException("File reuse source is not available.");
            }
            catch (InvalidOperationException exception) when (exception.Message == "Managed object is not available for transfer.")
            {
                throw new UnauthorizedAccessException("File reuse source is not available.");
            }
            if (content.TenantId != actor.TenantId || content.OwnerUserId != actor.UserId ||
                content.SecurityDomain != ManagedObjectSecurityDomain.ManagedFile)
                throw new UnauthorizedAccessException("File reuse source is not available.");
            if (source.ClassificationRevision != request.ExpectedClassificationRevision || source.ContentSha256 != digest ||
                content.PlaintextSha256 != digest || content.PlaintextLength != request.PlaintextLength)
                throw new ManagedFileReuseConflictException("SourceIdentityChanged");
            if (sourceAsset.NormalizedFileName == normalizedName)
                throw new ManagedFileReuseConflictException("DistinctFileNameRequired");

            var prior = await dbContext.FileAccessEvents.AsNoTracking().SingleOrDefaultAsync(item => item.Id == receiptId, ct);
            if (prior is not null)
            {
                if (prior.TenantId != actor.TenantId || prior.OwnerUserId != actor.UserId || prior.ActorId != actorId ||
                    !ProjectContext.Matches(prior.ProjectId, project) || prior.Operation != FileOperation.Metadata || !prior.Allowed ||
                    prior.ReasonCode != reason || prior.FileVersionId is not Guid priorVersionId)
                    throw new ManagedFileReuseConflictException("RequestIdentityMismatch");

                var targetExists = await dbContext.FileVersions.AsNoTracking().AnyAsync(version =>
                    version.Id == priorVersionId && version.FileAssetId == prior.FileAssetId &&
                    version.FileAsset!.TenantId == actor.TenantId && version.FileAsset.OwnerUserId == actor.UserId &&
                    version.FileAsset.State == FileAssetState.Active && ProjectContext.Matches(version.FileAsset.ProjectId, project) &&
                    version.Lifecycle != FileVersionLifecycle.LogicalDeleted, ct);
                if (!targetExists) throw new UnauthorizedAccessException("File reuse result is not available.");

                await EnsureReuseMetadataAccessAsync(actorId, project, prior.FileAssetId, ct);
                return new ManagedFileReuseReceipt(prior.FileAssetId, priorVersionId, sourceAsset.Id, source.Id, prior.CreatedAt, Replayed: true);
            }

            var targetNameExists = await dbContext.FileAssets.AsNoTracking().AnyAsync(asset =>
                asset.TenantId == actor.TenantId && asset.OwnerUserId == actor.UserId && asset.State == FileAssetState.Active &&
                ProjectContext.Matches(asset.ProjectId, project) && asset.NormalizedFileName == normalizedName, ct);
            if (targetNameExists) throw new ManagedFileReuseConflictException("DestinationFileNameUnavailable");

            var timestamp = clock.UtcNow;
            // Match the timestamp precision PostgreSQL retains for exact receipt replay.
            var now = timestamp.AddTicks(-(timestamp.Ticks % TimeSpan.TicksPerMicrosecond));
            var asset = new FileAsset
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = project,
                LogicalFileName = fileName,
                NormalizedFileName = normalizedName,
                State = FileAssetState.Active,
                CreatedByActorId = actorId,
                CreatedAt = now,
                UpdatedAt = now
            };
            await EnsureReuseMetadataAccessAsync(actorId, project, asset.Id, ct);
            var destination = new FileVersion
            {
                FileAssetId = asset.Id,
                ManagedObjectId = content.Id,
                VersionNumber = 1,
                ContentSha256 = digest,
                ContentType = source.ContentType,
                DeduplicationScopeKey = Hash($"explicit-managed-reuse:v1:{asset.Id:D}:{digest}"),
                Lifecycle = FileVersionLifecycle.IntegrityVerified,
                Classification = FileClassification.Restricted,
                SearchProjectionAllowed = false,
                EmbeddingAllowed = false,
                NeedsRescan = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            await dbContext.FileAssets.AddAsync(asset, ct);
            await dbContext.FileVersions.AddAsync(destination, ct);
            await dbContext.FileRelations.AddAsync(new FileRelation
            {
                FileAssetId = asset.Id,
                Kind = FileRelationKind.ParentFile,
                TargetProjectId = sourceProject,
                TargetId = sourceAsset.Id.ToString("D"),
                CreatedAt = now
            }, ct);
            await dbContext.FileAccessEvents.AddAsync(new FileAccessEvent
            {
                Id = receiptId,
                FileAssetId = asset.Id,
                FileVersionId = destination.Id,
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = project,
                ActorId = actorId,
                Operation = FileOperation.Metadata,
                Purpose = purpose,
                Allowed = true,
                ReasonCode = reason,
                CreatedAt = now
            }, ct);
            await dbContext.SaveChangesAsync(ct);
            return new ManagedFileReuseReceipt(asset.Id, destination.Id, sourceAsset.Id, source.Id, now);
        }, cancellationToken);
    }

    private async Task EnsureReuseMetadataAccessAsync(string principal, string project, Guid fileId, CancellationToken cancellationToken)
    {
        var access = await foundation.EvaluateAsync(project, principal, ["metadata"], "File", fileId.ToString("D"), cancellationToken);
        if (access.Decisions.Count != 1 || access.Decisions[0].Right != "metadata" || !access.Decisions[0].Allowed)
            throw new UnauthorizedAccessException("File reuse reference is not available.");
    }

    public Task<ManagedFileCreateResult> CreateAsync(CreateManagedFileRequest request, CancellationToken cancellationToken)
        => dbContext.ExecuteInTransactionAsync(async ct =>
        {
            var actor = RequireActor(SecurityScopes.MemoryWrite);
            var fileName = RequireText(request.FileName, nameof(request.FileName), 512);
            var normalizedFileName = NormalizeFileName(fileName);
            var purpose = RequireText(request.Purpose, nameof(request.Purpose), 200);
            var idempotencyKey = RequireText(request.IdempotencyKey, nameof(request.IdempotencyKey), 200);
            var projectId = string.IsNullOrWhiteSpace(request.ProjectId) ? null : ProjectContext.Normalize(request.ProjectId);
            if (projectId is not null) ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: true);

            var actorId = ActorId(actor);
            var receiptProject = projectId ?? string.Empty;
            var projectKey = ProjectContext.IdentityKey(receiptProject);
            var receiptReason = "Created:" + idempotencyKey;
            await dbContext.AcquireTransactionLockAsync($"managed-file-create-request:{actor.TenantId}:{actor.UserId}:{projectKey}:{Hash(idempotencyKey)}", ct);
            await dbContext.AcquireTransactionLockAsync($"managed-file:{actor.TenantId}:{actor.UserId}:{projectKey}:{normalizedFileName}", ct);
            var objectScope = Scope(dbContext.ManagedObjects.AsNoTracking(), actor)
                .Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId &&
                            (projectId == null || ProjectContext.Matches(x.ProjectId, projectId)));
            var uploaded = await objectScope
                .SingleOrDefaultAsync(x => x.Id == request.ManagedObjectId, ct)
                ?? throw new UnauthorizedAccessException("Managed object is not available.");

            var replay = await dbContext.FileAccessEvents.AsNoTracking()
                .Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId && x.ActorId == actorId &&
                            x.Operation == FileOperation.Metadata && x.Allowed && x.ReasonCode == receiptReason &&
                            Memory.Application.ProjectContext.Matches(x.ProjectId, receiptProject))
                .OrderByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .FirstOrDefaultAsync(ct);
            if (replay is not null)
            {
                var replayVersionId = replay.FileVersionId ?? throw new UnauthorizedAccessException("File version is not available.");
                var replayVersions = dbContext.FileVersions.AsNoTracking()
                    .Where(x => x.FileAssetId == replay.FileAssetId &&
                                x.FileAsset!.TenantId == actor.TenantId && x.FileAsset.OwnerUserId == actor.UserId &&
                                x.FileAsset.State != FileAssetState.LogicalDeleted && x.Lifecycle != FileVersionLifecycle.LogicalDeleted);
                replayVersions = projectId is null
                    ? replayVersions.Where(x => x.FileAsset!.ProjectId == null)
                    : replayVersions.Where(x => Memory.Application.ProjectContext.Matches(x.FileAsset!.ProjectId, projectId));
                var replayVersion = await replayVersions.SingleOrDefaultAsync(x => x.Id == replayVersionId, ct)
                    ?? throw new UnauthorizedAccessException("File version is not available.");
                if (!(await ReadRegistrationMetadataAccessAsync(actor, projectId, [replay.FileAssetId], ct)).Contains(replay.FileAssetId))
                    throw new UnauthorizedAccessException("File version is not available.");
                return Result(ManagedFileCreateOutcome.Created, replayVersion.FileAssetId, replayVersion, [], true);
            }

            if (uploaded.SecurityDomain != ManagedObjectSecurityDomain.ManagedFile || uploaded.State != ManagedObjectState.Ready ||
                string.IsNullOrWhiteSpace(uploaded.PlaintextSha256))
                throw new InvalidOperationException("Managed file content must be integrity verified and ready before logical file creation.");

            if (request.Intent == ManagedFileCreateIntent.CreateNewVersion && request.ExistingFileId is Guid targetFileId)
            {
                var availableTarget = await dbContext.FileAssets.AsNoTracking().AnyAsync(asset =>
                    asset.Id == targetFileId && asset.TenantId == actor.TenantId && asset.OwnerUserId == actor.UserId &&
                    ProjectContext.Matches(asset.ProjectId, projectId) && asset.State != FileAssetState.LogicalDeleted, ct);
                if (!availableTarget) throw new UnauthorizedAccessException("Existing file is not available.");
                await dbContext.AcquireTransactionLockAsync($"managed-file-delete:{targetFileId:D}", ct);
                if (!(await ReadRegistrationMetadataAccessAsync(actor, projectId, [targetFileId], ct)).Contains(targetFileId))
                    throw new UnauthorizedAccessException("Existing file is not available.");
            }
            var reusable = ReusableFileVersions(uploaded, actor, projectId);
            var selected = await FindRegistrationReuseCandidateAsync(reusable, actor, projectId, normalizedFileName, ct);
            if (selected is not null)
                await dbContext.AcquireTransactionLockAsync($"file-security:{selected.VersionId}", ct);
            await ManagedObjectLifecycle.LockForAttachmentAsync(dbContext, uploaded.Id, selected?.ObjectId, ct);
            var stillAvailable = await ManagedObjectLifecycle.Unclaimed(dbContext).AnyAsync(x =>
                x.Id == uploaded.Id && x.TenantId == uploaded.TenantId && x.OwnerUserId == uploaded.OwnerUserId &&
                ProjectContext.Matches(x.ProjectId, uploaded.ProjectId) && x.State == ManagedObjectState.Ready &&
                x.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile && x.EncryptionGeneration == uploaded.EncryptionGeneration &&
                x.PlaintextSha256 == uploaded.PlaintextSha256 && x.PlaintextLength == uploaded.PlaintextLength, ct);
            if (!stillAvailable) throw new InvalidOperationException("Managed file content must be integrity verified and ready before logical file creation.");

            var reused = selected is null ? null : await reusable
                .SingleOrDefaultAsync(version => version.Id == selected.VersionId && version.ManagedObjectId == selected.ObjectId &&
                    version.ManagedObject!.EncryptionGeneration == selected.EncryptionGeneration, ct);
            if (reused is not null &&
                !(await ReadRegistrationMetadataAccessAsync(actor, projectId, [reused.FileAssetId], ct)).Contains(reused.FileAssetId))
                reused = null;
            if (reused is not null && reused.FileAsset!.NormalizedFileName == normalizedFileName)
            {
                if (uploaded.Id != reused.ManagedObjectId)
                    await MarkRedundantUploadAsync(uploaded.Id, ct);
                await dbContext.SaveChangesAsync(ct);
                return Result(ManagedFileCreateOutcome.ExactDuplicate, reused.FileAssetId, reused, [], true);
            }

            var ownedAssets = dbContext.FileAssets.AsNoTracking()
                .Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId &&
                    x.State != FileAssetState.LogicalDeleted && ProjectContext.Matches(x.ProjectId, projectId));
            if (request.Intent == ManagedFileCreateIntent.Detect)
            {
                var sameName = await ownedAssets.Where(x => x.NormalizedFileName == normalizedFileName)
                    .OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync(ct);
                var accessible = await ReadRegistrationMetadataAccessAsync(actor, projectId, sameName, ct);
                if (accessible.Count > 0)
                    return new(ManagedFileCreateOutcome.PossibleExistingFile, null, null, null, null, null,
                        sameName.Where(accessible.Contains).ToArray(), false);
            }
            if (reused is not null && !request.SemanticPurposeConfirmed && request.Intent is not ManagedFileCreateIntent.CreateNewVersion)
            {
                var candidateFiles = await reusable.Select(version => version.FileAssetId).Distinct().ToArrayAsync(ct);
                var accessible = await ReadRegistrationMetadataAccessAsync(actor, projectId, candidateFiles, ct);
                if (accessible.Count > 0)
                    return new(ManagedFileCreateOutcome.RequiresSemanticPurposeDecision, null, null, null, null, null,
                        candidateFiles.Where(accessible.Contains).ToArray(), true);
                reused = null;
            }

            FileAsset asset;
            var versionNumber = 1;
            if (request.Intent == ManagedFileCreateIntent.CreateNewVersion)
            {
                if (!request.ExistingFileId.HasValue) throw new InvalidOperationException("CreateNewVersion requires ExistingFileId.");
                asset = await ownedAssets.SingleOrDefaultAsync(x => x.Id == request.ExistingFileId.Value, ct)
                    ?? throw new UnauthorizedAccessException("Existing file is not available.");
                if (!(await ReadRegistrationMetadataAccessAsync(actor, projectId, [asset.Id], ct)).Contains(asset.Id))
                    throw new UnauthorizedAccessException("Existing file is not available.");
                if (!string.Equals(asset.NormalizedFileName, normalizedFileName, StringComparison.Ordinal)) throw new InvalidOperationException("A new version must retain the logical filename.");
                var lastVersion = await dbContext.FileVersions.Where(x => x.FileAssetId == asset.Id)
                    .MaxAsync(x => (int?)x.VersionNumber, ct);
                versionNumber = checked((lastVersion ?? 0) + 1);
            }
            else
            {
                asset = new FileAsset
                {
                    TenantId = actor.TenantId,
                    OwnerUserId = actor.UserId,
                    ProjectId = projectId,
                    LogicalFileName = fileName,
                    NormalizedFileName = normalizedFileName,
                    State = projectId is null ? FileAssetState.Unassigned : FileAssetState.Active,
                    CreatedByActorId = actorId,
                    GovernanceReminderAt = projectId is null ? clock.UtcNow.AddDays(7) : null,
                    CreatedAt = clock.UtcNow,
                    UpdatedAt = clock.UtcNow
                };
                await dbContext.FileAssets.AddAsync(asset, ct);
            }

            // Byte reuse is decided above. The persisted key identifies this version, including when
            // a new asset replaces a logically deleted file whose immutable history still exists.
            var dedupKey = Hash(FormattableString.Invariant($"managed-file-version:v2:{asset.Id:D}:{versionNumber}"));
            var version = new FileVersion
            {
                FileAssetId = asset.Id,
                ManagedObjectId = reused?.ManagedObjectId ?? uploaded.Id,
                VersionNumber = versionNumber,
                ContentSha256 = uploaded.PlaintextSha256,
                ContentType = NormalizeContentType(request.ContentType),
                DeduplicationScopeKey = dedupKey,
                Lifecycle = FileVersionLifecycle.IntegrityVerified,
                Classification = FileClassification.Restricted,
                SearchProjectionAllowed = false,
                EmbeddingAllowed = false,
                NeedsRescan = true,
                CreatedAt = clock.UtcNow,
                UpdatedAt = clock.UtcNow
            };
            if (uploaded.Id != version.ManagedObjectId)
                await MarkRedundantUploadAsync(uploaded.Id, ct);
            await dbContext.FileVersions.AddAsync(version, ct);
            await dbContext.FileAccessEvents.AddAsync(new FileAccessEvent
            {
                FileAssetId = asset.Id,
                FileVersionId = version.Id,
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = receiptProject,
                ActorId = actorId,
                Operation = FileOperation.Metadata,
                Purpose = purpose,
                Allowed = true,
                ReasonCode = receiptReason,
                CreatedAt = clock.UtcNow
            }, ct);
            await dbContext.SaveChangesAsync(ct);
            return Result(ManagedFileCreateOutcome.Created, asset.Id, version, [], reused is not null);
        }, cancellationToken);

    private sealed record RegistrationReuseCandidate(Guid VersionId, Guid FileId, Guid ObjectId, int EncryptionGeneration);

    private async Task<RegistrationReuseCandidate?> FindRegistrationReuseCandidateAsync(
        IQueryable<FileVersion> versions, ContextHubRequestActor actor, string? projectId, string normalizedFileName,
        CancellationToken cancellationToken)
    {
        const int batchSize = 64;
        var candidates = versions
            .OrderByDescending(version => version.FileAsset!.NormalizedFileName == normalizedFileName)
            .ThenByDescending(version => version.VersionNumber)
            .ThenBy(version => version.Id)
            .Select(version => new RegistrationReuseCandidate(
                version.Id, version.FileAssetId, version.ManagedObjectId, version.ManagedObject!.EncryptionGeneration));
        for (var offset = 0; ; offset = checked(offset + batchSize))
        {
            var batch = await candidates.Skip(offset).Take(batchSize).ToArrayAsync(cancellationToken);
            var fileIds = batch.Select(candidate => candidate.FileId).Distinct().ToArray();
            var accessible = await ReadRegistrationMetadataAccessAsync(actor, projectId, fileIds, cancellationToken);
            var selected = batch.FirstOrDefault(candidate => accessible.Contains(candidate.FileId));
            if (selected is not null || batch.Length < batchSize) return selected;
        }
    }

    private async Task<HashSet<Guid>> ReadRegistrationMetadataAccessAsync(
        ContextHubRequestActor actor, string? projectId, IReadOnlyCollection<Guid> ownedFileIds, CancellationToken cancellationToken)
    {
        if (ownedFileIds.Count == 0 || projectId is null) return ownedFileIds.ToHashSet();

        const string metadata = "metadata";
        string[] rights = [metadata];
        var principal = ActorId(actor);
        var scope = EffectiveRightsAuthorityScope.FromActor(actor);
        var authority = await dbContext.ReadEffectiveRightsAuthorityAsync(
            projectId, principal, rights, scope.TenantId, scope.OwnerUserId, cancellationToken);
        var readable = new HashSet<Guid>();
        foreach (var fileId in ownedFileIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evaluated = EffectiveRightsEvaluator.EvaluateWithoutCache(new EffectiveRightsRequest(
                projectId, principal, rights, authority.Edges, authority.Rules, authority.Revisions, "File", fileId.ToString("D")));
            // Legacy registration permits same-owner deduplication when no ACL applies.
            // A configured deny must hide the candidate and prevent attaching its object.
            if (evaluated.Decisions is [{ Right: metadata, Allowed: true } or { Right: metadata, Tier: "DefaultDeny" }])
                readable.Add(fileId);
        }
        return readable;
    }

    private IQueryable<FileVersion> ReusableFileVersions(ManagedObject uploaded, ContextHubRequestActor actor, string? projectId)
    {
        var objects = ManagedObjectLifecycle.Unclaimed(dbContext).Where(x =>
            x.TenantId == uploaded.TenantId && x.OwnerUserId == uploaded.OwnerUserId &&
            ProjectContext.Matches(x.ProjectId, uploaded.ProjectId) && x.State == ManagedObjectState.Ready &&
            x.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile && x.PlaintextSha256 == uploaded.PlaintextSha256 &&
            x.PlaintextLength == uploaded.PlaintextLength);
        return dbContext.FileVersions.AsNoTracking().Include(x => x.FileAsset)
            .Where(version => version.FileAsset!.TenantId == actor.TenantId && version.FileAsset.OwnerUserId == actor.UserId &&
                ProjectContext.Matches(version.FileAsset.ProjectId, projectId) && version.FileAsset.State != FileAssetState.LogicalDeleted &&
                version.Lifecycle != FileVersionLifecycle.LogicalDeleted && version.Classification != FileClassification.Quarantined &&
                version.ContentSha256 == uploaded.PlaintextSha256 && objects.Any(x => x.Id == version.ManagedObjectId));
    }

    private async Task MarkRedundantUploadAsync(Guid objectId, CancellationToken ct)
    {
        if (await ManagedObjectLifecycle.HasLiveReferenceAsync(dbContext, objectId, ct)) return;
        var redundant = await dbContext.ManagedObjects.SingleAsync(x => x.Id == objectId, ct);
        redundant.State = ManagedObjectState.Orphaned;
        redundant.UpdatedAt = clock.UtcNow;
    }

    // Isolated sender intake. The callback receives only the bounded identity and
    // policy, with no means to open the object's content through this interface.
    internal async Task<FileVersion> SubmitIsolatedScanAsync(ManagedFileScanTarget target,
        Func<ManagedFileScanInput, CancellationToken, Task<FileSecurityAssessment>> scan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scan);
        var project = RequireText(target.ProjectId, nameof(target.ProjectId), 512);
        if (target.TenantId == Guid.Empty || target.OwnerUserId == Guid.Empty || target.FileId == Guid.Empty ||
            target.FileVersionId == Guid.Empty || target.ClassificationRevision < 1 ||
            ProjectContext.Matches(project, ProjectContext.DefaultProjectId) || ProjectContext.IsShared(project) ||
            ProjectContext.IsUser(project) || project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal) ||
            project.Any(char.IsControl))
            throw new ArgumentException("A concrete, versioned project file is required.", nameof(target));

        target = target with { ProjectId = ProjectContext.Normalize(project) };
        var actor = RequireActor(SecurityScopes.SecurityManage);
        EnsureScanActor(actor, target);
        var policy = scanPolicyOptions?.Value;
        if (policy is not { Enabled: true } || !policy.IsValid())
            throw new FileSecurityAssessmentConflictException("Scoped scan intake requires an enabled, complete scan policy.");

        var input = new ManagedFileScanInput(target, policy.ScannerSetVersion, policy.SecurityPolicyVersion);
        var version = await LoadVersionAsync(target.FileVersionId, actor, cancellationToken, track: false);
        await EnsureScanTargetAsync(version, actor, target, cancellationToken);
        var admission = new ScanAdmission(input, actor.UserId!.Value, actor.AuthenticationSessionId, version.ManagedObjectId, version.ContentSha256);

        var assessment = await scan(input, cancellationToken);
        ArgumentNullException.ThrowIfNull(assessment);
        if (assessment.ExpectedClassificationRevision != target.ClassificationRevision)
            throw new FileClassificationConflictException();
        if (assessment.ScannerSetVersion != input.ScannerSetVersion || assessment.SecurityPolicyVersion != input.SecurityPolicyVersion)
            throw new FileSecurityAssessmentConflictException("The report must match the admitted scan policy.");

        return await ApplySecurityAssessmentCoreAsync(target.FileVersionId, assessment, cancellationToken, admission);
    }

    private sealed record ScanAdmission(ManagedFileScanInput Input, Guid PrincipalId, string SessionId, Guid ObjectId, string ContentSha256);

    private static void EnsureScanActor(ContextHubRequestActor actor, ManagedFileScanTarget target)
    {
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        if (!actor.IsAuthenticated || !actor.HasUser || actor.TenantId != target.TenantId ||
            actor.AllowedProjectIds is not [var project] || !ProjectContext.Matches(project, target.ProjectId))
            throw new UnauthorizedAccessException("The scanner identity does not authorize this project file.");
    }

    private async Task EnsureScanTargetAsync(FileVersion version, ContextHubRequestActor actor,
        ManagedFileScanTarget target, CancellationToken cancellationToken)
    {
        EnsureFileSecurityScope(version, actor);
        var asset = version.FileAsset;
        if (asset is null || asset.Id != target.FileId || asset.TenantId != target.TenantId ||
            asset.OwnerUserId != target.OwnerUserId || !ProjectContext.Matches(asset.ProjectId, target.ProjectId))
            throw new UnauthorizedAccessException("File version is not available.");
        await GovernanceProjectScopeResolver.EnsureDurableGrantsAsync(
            dbContext, target.TenantId, [target.ProjectId], requireWrite: true, cancellationToken);
        if (version.ClassificationRevision != target.ClassificationRevision)
            throw new FileClassificationConflictException();
        if (asset.State != FileAssetState.Active || version.Classification == FileClassification.Quarantined ||
            version.Lifecycle is not (FileVersionLifecycle.IntegrityVerified or FileVersionLifecycle.NeedsRescan) ||
            !await dbContext.ManagedObjects.AsNoTracking().AnyAsync(content => content.Id == version.ManagedObjectId &&
                content.TenantId == target.TenantId && content.OwnerUserId == target.OwnerUserId &&
                ProjectContext.Matches(content.ProjectId, target.ProjectId) && content.State == ManagedObjectState.Ready &&
                content.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile && content.PlaintextSha256 == version.ContentSha256,
                cancellationToken))
            throw new FileSecurityAssessmentConflictException("File version is not available for this scan.");
    }

    public Task<FileVersion> ApplySecurityAssessmentAsync(Guid fileVersionId, FileSecurityAssessment assessment, CancellationToken cancellationToken)
        => ApplySecurityAssessmentCoreAsync(fileVersionId, assessment, cancellationToken);

    private Task<FileVersion> ApplySecurityAssessmentCoreAsync(Guid fileVersionId, FileSecurityAssessment assessment,
        CancellationToken cancellationToken, ScanAdmission? admission = null)
        => dbContext.ExecuteInTransactionAsync(async ct =>
        {
            var actor = RequireActor(SecurityScopes.SecurityManage);
            await dbContext.AcquireTransactionLockAsync($"file-security:{fileVersionId}", ct);
            var version = await LoadVersionAsync(fileVersionId, actor, ct);
            EnsureFileSecurityScope(version, actor);
            var configuredPolicy = scanPolicyOptions?.Value;
            var currentPolicy = configuredPolicy is { Enabled: true } ? configuredPolicy : null;
            if (currentPolicy is not null && !currentPolicy.IsValid())
                throw new FileSecurityAssessmentConflictException("The managed file scan policy is incomplete.");
            if (admission is not null)
            {
                EnsureScanActor(actor, admission.Input.Target);
                if (actor.UserId != admission.PrincipalId || actor.AuthenticationSessionId != admission.SessionId)
                    throw new UnauthorizedAccessException("The scanner identity changed before submission.");
                var current = await LoadVersionAsync(fileVersionId, actor, ct, track: false);
                if (current.ManagedObjectId != admission.ObjectId || current.ContentSha256 != admission.ContentSha256 ||
                    currentPolicy is null || currentPolicy.ScannerSetVersion != admission.Input.ScannerSetVersion ||
                    currentPolicy.SecurityPolicyVersion != admission.Input.SecurityPolicyVersion)
                    throw new FileSecurityAssessmentConflictException("The file content or scan policy changed before submission.");
                await ManagedObjectLifecycle.LockSharedAsync(dbContext, admission.ObjectId, ct);
                await EnsureScanTargetAsync(current, actor, admission.Input.Target, ct);
                if (version.ClassificationRevision != current.ClassificationRevision || version.Lifecycle != current.Lifecycle ||
                    version.Classification != current.Classification || version.NeedsRescan != current.NeedsRescan ||
                    version.ManagedObjectId != current.ManagedObjectId || version.ContentSha256 != current.ContentSha256)
                    throw new FileClassificationConflictException();
            }

            var isQuarantineRescan = version.Classification == FileClassification.Quarantined &&
                                     version.Lifecycle == FileVersionLifecycle.Quarantined && version.NeedsRescan;
            if ((assessment.ExpectedClassificationRevision is long expectedRevision && expectedRevision != version.ClassificationRevision) ||
                ((isQuarantineRescan || (currentPolicy is not null && version.Lifecycle == FileVersionLifecycle.NeedsRescan)) &&
                    !assessment.ExpectedClassificationRevision.HasValue))
            {
                throw new FileClassificationConflictException();
            }
            if (isQuarantineRescan && !await HasQuarantineRescanApprovalAsync(version, actor, ct))
                throw new FileSecurityAssessmentConflictException("The current quarantine rescan requires recorded approval.");
            var now = clock.UtcNow;
            var (scannerSetVersion, policyVersion, findings, completedRules) = ReadAssessmentInput(assessment);
            if (!isQuarantineRescan && currentPolicy is not null &&
                (scannerSetVersion != currentPolicy.ScannerSetVersion || policyVersion != currentPolicy.SecurityPolicyVersion))
                throw new FileSecurityAssessmentConflictException("The assessment must match the current scanner and security policy.");

            if (isQuarantineRescan && (!assessment.ScannerAvailable || !assessment.ParserSupported ||
                scannerSetVersion != (currentPolicy?.ScannerSetVersion ?? version.ScannerSetVersion) ||
                policyVersion != (currentPolicy?.SecurityPolicyVersion ?? version.SecurityPolicyVersion)))
            {
                await RecordAccessAsync(version, actor, FileOperation.SecurityRescan, "quarantine-rescan", false, "CurrentCompleteScanRequired", ct);
                return version;
            }

            FileSecurityFindingDraft[] drafts;
            if (!assessment.ScannerAvailable)
            {
                drafts = [new("scanner-unavailable", SecurityFindingCategory.ScanFailure, SecurityFindingSeverity.High, 1m, scannerSetVersion, Hash("scanner-unavailable"), "scanner unavailable")];
            }
            else
            {
                if (!assessment.ParserSupported)
                {
                    var unsupported = new FileSecurityFindingDraft("parser-unsupported", SecurityFindingCategory.ScanFailure, SecurityFindingSeverity.High,
                        1m, scannerSetVersion, Hash("parser-unsupported"), "parser unsupported");
                    findings[(unsupported.ScannerRuleId, unsupported.EvidenceHash)] = unsupported;
                }
                drafts = findings.Values.ToArray();
            }

            var next = FileSecurityPolicy.Classify(drafts, assessment.ScannerAvailable, assessment.ParserSupported);
            if (isQuarantineRescan)
            {
                var reviewed = await ReviewQuarantineFindingsAsync(version.Id, next, drafts, completedRules, ct);
                if (!reviewed.HasValue)
                {
                    await RecordAccessAsync(version, actor, FileOperation.SecurityRescan, "quarantine-rescan", false, "ScannerRuleCoverageRequired", ct);
                    return version;
                }
                next = reviewed.Value;
            }

            var escalation = next > version.Classification;
            FileSecurityFinding[] resolvedScanFailures = [];
            if (next < version.Classification && !isQuarantineRescan &&
                (version.LastScanAt.HasValue || version.Classification == FileClassification.Quarantined))
            {
                if (assessment.ScannerAvailable && assessment.ParserSupported && version.Classification == FileClassification.Restricted &&
                    version.Lifecycle == FileVersionLifecycle.NeedsRescan && version.NeedsRescan)
                {
                    resolvedScanFailures = await ReadInitialScanFailuresAsync(version.Id, ct);
                }
                if (resolvedScanFailures.Length == 0)
                    throw new FileSecurityAssessmentConflictException("Security classification cannot be downgraded automatically.");
                if (!assessment.ExpectedClassificationRevision.HasValue)
                    throw new FileClassificationConflictException();
                if (resolvedScanFailures.Any(failure => findings.ContainsKey((failure.ScannerRuleId, failure.EvidenceHash))))
                    throw new FileSecurityAssessmentConflictException("The complete scan still reports an initial scan failure.");
            }
            FileSecurityFinding[] matchingFindings = [];
            if (drafts.Length > 0)
            {
                var ruleIds = drafts.Select(draft => draft.ScannerRuleId).Distinct().ToArray();
                var evidenceHashes = drafts.Select(draft => draft.EvidenceHash).Distinct().ToArray();
                matchingFindings = await dbContext.FileSecurityFindings.Where(finding =>
                    finding.FileVersionId == fileVersionId && ruleIds.Contains(finding.ScannerRuleId) &&
                    evidenceHashes.Contains(finding.EvidenceHash)).ToArrayAsync(ct);
            }
            var existingFindings = matchingFindings.ToDictionary(finding => (finding.ScannerRuleId, finding.EvidenceHash));
            foreach (var draft in drafts)
            {
                if (existingFindings.TryGetValue((draft.ScannerRuleId, draft.EvidenceHash), out var existing))
                {
                    if (existing.Disposition == SecurityFindingDisposition.Resolved)
                        existing.Disposition = SecurityFindingDisposition.Confirmed;
                }
                else
                {
                    await dbContext.FileSecurityFindings.AddAsync(new FileSecurityFinding
                    {
                        FileVersionId = fileVersionId,
                        ScannerRuleId = draft.ScannerRuleId,
                        Category = draft.Category,
                        Severity = draft.Severity,
                        Confidence = draft.Confidence,
                        ScannerVersion = draft.ScannerVersion,
                        DetectedAt = now,
                        Disposition = SecurityFindingDisposition.Confirmed,
                        EvidenceHash = draft.EvidenceHash,
                        RedactedEvidence = draft.RedactedEvidence
                    }, ct);
                }
            }
            foreach (var failure in resolvedScanFailures)
                failure.Disposition = SecurityFindingDisposition.Resolved;

            version.Classification = next;
            version.ClassificationRevision++;
            version.LastScanAt = now;
            version.ScannerSetVersion = scannerSetVersion;
            version.SecurityPolicyVersion = policyVersion;
            version.NeedsRescan = !assessment.ScannerAvailable || !assessment.ParserSupported;
            version.Lifecycle = next == FileClassification.Quarantined
                ? FileVersionLifecycle.Quarantined
                : version.NeedsRescan ? FileVersionLifecycle.NeedsRescan : FileVersionLifecycle.Ready;
            version.SearchProjectionAllowed = next is FileClassification.Normal or FileClassification.Sensitive;
            version.EmbeddingAllowed = next is FileClassification.Normal or FileClassification.Sensitive;
            version.UpdatedAt = now;
            if (escalation || !version.SearchProjectionAllowed) await InvalidateRepresentationsAsync(version, now, ct);
            await UpsertSearchProjectionAsync(version, now, ct);
            if (isQuarantineRescan)
            {
                var cleared = next != FileClassification.Quarantined;
                await RecordAccessAsync(version, actor, FileOperation.SecurityRescan, "quarantine-rescan", cleared,
                    cleared ? "QuarantineClearedAfterVerifiedRescan" : "RescanConfirmedHighFinding", ct);
            }
            else
            {
                var reason = (assessment.ScannerAvailable, assessment.ParserSupported) switch
                {
                    (false, _) => ManagedFileAssessmentEventCodes.ScannerUnavailable,
                    (_, false) => ManagedFileAssessmentEventCodes.ParserUnsupported,
                    _ => ManagedFileAssessmentEventCodes.Applied
                };
                await RecordAccessAsync(version, actor, FileOperation.SecurityRescan, ManagedFileAssessmentEventCodes.Purpose, true, reason, ct);
            }
            return version;
        }, cancellationToken);

    private async Task<FileSecurityFinding[]> ReadInitialScanFailuresAsync(Guid versionId, CancellationToken cancellationToken)
    {
        // An incomplete scan must be the only reason recorded for the restricted version.
        var assessments = dbContext.FileAccessEvents.Where(entry => entry.FileVersionId == versionId &&
            entry.Operation == FileOperation.SecurityRescan && entry.Purpose == ManagedFileAssessmentEventCodes.Purpose && entry.Allowed);
        if (!await assessments.AnyAsync(entry => entry.ReasonCode == ManagedFileAssessmentEventCodes.ScannerUnavailable ||
                entry.ReasonCode == ManagedFileAssessmentEventCodes.ParserUnsupported, cancellationToken) ||
            await assessments.AnyAsync(entry => entry.ReasonCode == ManagedFileAssessmentEventCodes.Applied, cancellationToken))
        {
            return [];
        }

        var failures = await dbContext.FileSecurityFindings.Where(finding => finding.FileVersionId == versionId)
            .Take(3).ToArrayAsync(cancellationToken);
        var scannerEvidenceHash = Hash("scanner-unavailable");
        var parserEvidenceHash = Hash("parser-unsupported");
        if (failures.Length > 2 || failures.Any(finding =>
                finding.Category != SecurityFindingCategory.ScanFailure ||
                finding.Severity != SecurityFindingSeverity.High ||
                finding.Disposition != SecurityFindingDisposition.Confirmed ||
                !((finding.ScannerRuleId == "scanner-unavailable" && finding.EvidenceHash == scannerEvidenceHash &&
                    finding.RedactedEvidence == "scanner unavailable") ||
                  (finding.ScannerRuleId == "parser-unsupported" && finding.EvidenceHash == parserEvidenceHash &&
                    finding.RedactedEvidence == "parser unsupported"))))
        {
            return [];
        }

        return failures;
    }

    private async Task<FileClassification?> ReviewQuarantineFindingsAsync(Guid versionId, FileClassification proposedClassification,
        IReadOnlyList<FileSecurityFindingDraft> findings, IReadOnlySet<string> completedRules, CancellationToken cancellationToken)
    {
        if (findings.Any(finding => finding.Severity >= SecurityFindingSeverity.High))
            return FileClassification.Quarantined;

        var reproduced = findings.Select(finding => (finding.ScannerRuleId, finding.EvidenceHash)).ToHashSet();
        var activeFindings = await dbContext.FileSecurityFindings
            .Where(finding => finding.FileVersionId == versionId &&
                (finding.Disposition == SecurityFindingDisposition.Open || finding.Disposition == SecurityFindingDisposition.Confirmed))
            .ToArrayAsync(cancellationToken);
        if (activeFindings.Any(finding => finding.Severity >= SecurityFindingSeverity.High &&
            reproduced.Contains((finding.ScannerRuleId, finding.EvidenceHash))))
            return FileClassification.Quarantined;

        var absentFindings = activeFindings.Where(finding => !reproduced.Contains((finding.ScannerRuleId, finding.EvidenceHash))).ToArray();
        if (completedRules.Count == 0 || absentFindings.Any(finding => !completedRules.Contains(finding.ScannerRuleId)))
            return null;

        foreach (var finding in absentFindings) finding.Disposition = SecurityFindingDisposition.Resolved;
        return proposedClassification;
    }

    public async Task<FileOperationDecision> AuthorizeOperationAsync(Guid fileVersionId, FileOperation operation, string purpose, CancellationToken cancellationToken)
    {
        var actor = RequireActor(SecurityScopes.MemoryRead);
        var version = await LoadVersionAsync(fileVersionId, actor, cancellationToken, track: false,
            requireUploaderForUnassigned: operation is FileOperation.Metadata or FileOperation.Read);
        EnsureFileSecurityScope(version, actor, write: false);
        var projectId = version.FileAsset!.ProjectId;
        var normalizedPurpose = purpose?.Trim() ?? string.Empty;
        var policy = FileSecurityPolicy.Authorize(version.Classification, operation, normalizedPurpose, actor.IsAdmin || actor.HasScope(SecurityScopes.SecurityManage));
        var allowed = policy.Allowed;
        var reason = policy.ReasonCode;
        if (allowed && projectId is not null && operation is not FileOperation.SecurityRescan and not FileOperation.SecurityRelease)
        {
            var principal = actor.UserId?.ToString("D") ?? actor.Username;
            var right = operation.ToString().ToLowerInvariant();
            var effective = await foundation.EvaluateAsync(projectId, principal, [right], "File", version.FileAssetId.ToString("D"), cancellationToken);
            allowed = effective.Decisions.Single().Allowed;
            if (!allowed) reason = "EffectiveRightDenied";
        }
        if (projectId is null && !actor.IsAdmin && version.FileAsset.OwnerUserId != actor.UserId)
        {
            allowed = false;
            reason = "UnassignedUploaderOrAdminOnly";
        }
        if (allowed && RequiresScannedContent(operation) && !IsContentReady(version))
        {
            allowed = false;
            reason = "SecurityScanRequired";
        }
        await RecordAccessAsync(version, actor, operation, normalizedPurpose, allowed, reason, cancellationToken);
        return new(allowed, reason, version.Classification, version.ClassificationRevision);
    }

    public Task<FileRepresentation> AddRepresentationAsync(CreateFileRepresentationRequest request, CancellationToken cancellationToken)
        => dbContext.ExecuteInTransactionAsync(async ct =>
        {
            var actor = RequireActor(SecurityScopes.MemoryWrite);
            await dbContext.AcquireTransactionLockAsync($"file-security:{request.FileVersionId}", ct);
            var version = await LoadVersionAsync(request.FileVersionId, actor, ct, track: false);
            EnsureFileSecurityScope(version, actor);
            if (request.Classification < version.Classification) throw new InvalidOperationException("Derived representations cannot downgrade source classification.");
            var operation = request.Kind switch
            {
                FileRepresentationKind.Ocr => FileOperation.Ocr,
                FileRepresentationKind.SearchProjection => FileOperation.SearchIndex,
                _ => FileOperation.Extract
            };
            var decision = FileSecurityPolicy.Authorize(version.Classification, operation, "controlled-service", actor.IsAdmin || actor.HasScope(SecurityScopes.SecurityManage));
            if (!decision.Allowed) throw new UnauthorizedAccessException("The current classification forbids this derived representation.");
            if (!IsContentReady(version)) throw new UnauthorizedAccessException("File content requires a completed security scan.");
            var contentHash = NormalizeHash(request.ContentHash);
            if (request.ManagedObjectId is Guid objectId)
            {
                await ManagedObjectLifecycle.LockAsync(dbContext, objectId, ct);
                var asset = version.FileAsset!;
                var projectId = asset.ProjectId ?? throw new UnauthorizedAccessException("Managed representation content is not available.");
                var available = await ManagedObjectLifecycle.Unclaimed(dbContext).AnyAsync(x =>
                    x.Id == objectId && x.TenantId == asset.TenantId && x.OwnerUserId == asset.OwnerUserId &&
                    ProjectContext.Matches(x.ProjectId, projectId) && x.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile &&
                    x.State == ManagedObjectState.Ready && x.PlaintextSha256 == contentHash, ct);
                if (!available) throw new UnauthorizedAccessException("Managed representation content is not available.");
            }
            var representation = new FileRepresentation
            {
                FileVersionId = version.Id,
                ManagedObjectId = request.ManagedObjectId,
                Kind = request.Kind,
                Classification = request.Classification,
                SourceClassificationRevision = version.ClassificationRevision,
                ContentHash = contentHash,
                CreatedAt = clock.UtcNow
            };
            await dbContext.FileRepresentations.AddAsync(representation, ct);
            await dbContext.SaveChangesAsync(ct);
            return representation;
        }, cancellationToken);

    public Task<QuarantineReleaseResult> RequestQuarantineReleaseAsync(QuarantineReleaseRequest request, CancellationToken cancellationToken)
        => dbContext.ExecuteInTransactionAsync(async ct =>
        {
            var actor = RequireActor(SecurityScopes.SecurityManage);
            await dbContext.AcquireTransactionLockAsync($"file-security:{request.FileVersionId}", ct);
            var version = await LoadVersionAsync(request.FileVersionId, actor, ct);
            EnsureFileSecurityScope(version, actor);
            if (version.ClassificationRevision != request.ExpectedClassificationRevision) throw new FileClassificationConflictException();
            if (version.Classification != FileClassification.Quarantined || version.Lifecycle != FileVersionLifecycle.Quarantined) throw new FileQuarantineReleaseConflictException("Only quarantined files can enter release review.");
            if (version.NeedsRescan && await HasQuarantineRescanApprovalAsync(version, actor, ct))
                throw new FileQuarantineReleaseConflictException("This version already has a quarantine rescan pending.");
            var reason = RequireText(request.Reason, nameof(request.Reason), 1000);
            var approval = request.ExternalApprovalReference?.Trim() ?? string.Empty;
            var approvalPurpose = $"quarantine-release:{version.Id:D}:{version.ClassificationRevision.ToString(CultureInfo.InvariantCulture)}";
            var verified = approval.Length > 0 && await approvalVerifier.VerifyAsync(ActorId(actor), approval, approvalPurpose, ct);
            if (!verified)
            {
                await RecordAccessAsync(version, actor, FileOperation.SecurityRelease, reason, false, "RequiresExternalApproval", ct);
                return new QuarantineReleaseResult(false, true, version.ClassificationRevision, version.Lifecycle);
            }
            // The database requires Quarantined lifecycle for Quarantined classification.
            // Keep both while the approved review is pending.
            version.NeedsRescan = true;
            version.ClassificationRevision++;
            version.UpdatedAt = clock.UtcNow;
            await InvalidateRepresentationsAsync(version, clock.UtcNow, ct);
            await RecordAccessAsync(version, actor, FileOperation.SecurityRelease, reason, true,
                ManagedFileQuarantineRescanApproval.ReasonForRevision(version.ClassificationRevision), ct);
            return new QuarantineReleaseResult(true, false, version.ClassificationRevision, version.Lifecycle);
        }, cancellationToken);

    private Task<bool> HasQuarantineRescanApprovalAsync(FileVersion version, ContextHubRequestActor actor, CancellationToken cancellationToken)
    {
        var approvalReason = ManagedFileQuarantineRescanApproval.ReasonForRevision(version.ClassificationRevision);
        return ManagedFileQuarantineRescanApproval.Records(dbContext.FileAccessEvents, actor.TenantId, version.FileAssetId, version.Id)
            .AnyAsync(approval => approval.ReasonCode == approvalReason, cancellationToken);
    }

    private static void EnsureFileSecurityScope(FileVersion version, ContextHubRequestActor actor, bool write = true)
    {
        if (version.FileAsset is null || version.FileAsset.State == FileAssetState.LogicalDeleted ||
            version.Lifecycle == FileVersionLifecycle.LogicalDeleted)
            throw new UnauthorizedAccessException("File version is not available.");
        if (version.FileAsset.ProjectId is string projectId)
        {
            try
            {
                ActorAuthorization.EnsureProjectAllowed(actor, projectId, write);
            }
            catch (UnauthorizedAccessException)
            {
                throw new UnauthorizedAccessException("File version is not available.");
            }
        }
    }

    public Task<FileDeleteResult> RequestDeleteAsync(FileDeleteRequest request, CancellationToken cancellationToken)
        => dbContext.ExecuteInTransactionAsync<FileDeleteResult>(async ct =>
        {
            var actor = RequireActor(SecurityScopes.MemoryWrite);
            var scopedAsset = Scope(dbContext.FileAssets, actor).Where(x => x.Id == request.FileId);
            var target = request.Target;
            string? scopedReason = null;
            if (target is not null)
            {
                target = ValidateDeleteTarget(request);
                scopedReason = request.Reason.Trim();
                ActorAuthorization.EnsureProjectAllowed(actor, target.ProjectId, write: true);
                scopedAsset = scopedAsset.Where(asset => ProjectContext.Matches(asset.ProjectId, target.ProjectId));
            }
            if (!await scopedAsset.AnyAsync(ct)) throw new UnauthorizedAccessException("File is not available.");
            var requestId = RequireText(request.RequestId, nameof(request.RequestId), 200);
            var storedRequestId = target is null ? requestId : BuildScopedDeleteRequestId(actor, request.FileId, target, scopedReason!, requestId);
            await dbContext.AcquireTransactionLockAsync($"managed-file-delete:{request.FileId:D}", ct);
            var snapshot = await scopedAsset.AsNoTracking().Include(x => x.Versions).SingleOrDefaultAsync(ct)
                ?? throw new UnauthorizedAccessException("File is not available.");
            if (snapshot.ProjectId is { } assetProject)
                ActorAuthorization.EnsureProjectAllowed(actor, assetProject, write: true);
            if (target is not null)
                await EnsureScopedDeleteAccessAsync(actor, snapshot, target.ProjectId, ct);
            var replay = await ReadDeleteReplayAsync(snapshot.Id, storedRequestId, target is not null, ct);
            if (replay is not null) return replay;

            var versionIds = snapshot.Versions.Select(version => version.Id).Order().ToArray();
            if (versionIds.Length == 0) throw new InvalidOperationException("File has no version.");
            foreach (var versionId in versionIds)
                await dbContext.AcquireTransactionLockAsync($"file-security:{versionId}", ct);

            var versionScope = await scopedAsset.AsNoTracking().Include(x => x.Versions).SingleOrDefaultAsync(ct)
                ?? throw new UnauthorizedAccessException("File is not available.");
            if (!versionScope.Versions.Select(version => version.Id).Order().SequenceEqual(versionIds))
                throw DeleteAuthorityConflict(target is not null);
            var objectIds = await ReadDeleteObjectIdsAsync(versionScope.Versions, versionIds, ct);
            foreach (var objectId in objectIds)
                await ManagedObjectLifecycle.LockAsync(dbContext, objectId, ct);

            // Every wait can expose a newer authority snapshot. Decide from persisted rows under all locks.
            var authority = await scopedAsset.AsNoTracking().Include(x => x.Versions).Include(x => x.Relations).SingleOrDefaultAsync(ct)
                ?? throw new UnauthorizedAccessException("File is not available.");
            if (authority.ProjectId is { } authorityProject)
                ActorAuthorization.EnsureProjectAllowed(actor, authorityProject, write: true);
            if (target is not null)
                await EnsureScopedDeleteAccessAsync(actor, authority, target.ProjectId, ct);
            replay = await ReadDeleteReplayAsync(authority.Id, storedRequestId, target is not null, ct);
            if (replay is not null) return replay;
            if (!authority.Versions.Select(version => version.Id).Order().SequenceEqual(versionIds) ||
                !(await ReadDeleteObjectIdsAsync(authority.Versions, versionIds, ct)).SequenceEqual(objectIds) ||
                await dbContext.ManagedObjectReclaimClaims.AnyAsync(claim => objectIds.Contains(claim.ManagedObjectId), ct))
                throw DeleteAuthorityConflict(target is not null);

            if (target is not null)
            {
                var latest = authority.Versions.Where(version => version.Lifecycle != FileVersionLifecycle.LogicalDeleted)
                    .MaxBy(version => version.VersionNumber);
                if (authority.State == FileAssetState.LogicalDeleted || latest is null ||
                    latest.Id != target.LatestVersionId || latest.ClassificationRevision != target.ClassificationRevision)
                    throw DeleteAuthorityConflict(scoped: true);
            }

            if (authority.Versions.Any(x => x.Classification == FileClassification.Quarantined))
            {
                ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.SecurityManage);
            }
            var legalHold = authority.Relations.Any(x => x.Kind is FileRelationKind.LegalHold or FileRelationKind.SecurityHold);
            var referenceBlocked = authority.Relations.Any(x => x.Kind is FileRelationKind.Discussion or FileRelationKind.WorkItem);
            var blocked = legalHold || referenceBlocked;
            var now = clock.UtcNow;
            var records = authority.Versions.Select(x => x.ManagedObjectId).Distinct().Select(managedObjectId => new FileDeletionRecord
            {
                FileAssetId = authority.Id,
                ManagedObjectId = managedObjectId,
                State = FileDeletionState.DeleteRequested,
                LegalHold = legalHold,
                ReferenceBlocked = referenceBlocked,
                Reason = scopedReason ?? RequireText(request.Reason, nameof(request.Reason), 1000),
                RequestId = storedRequestId,
                CreatedAt = now,
                UpdatedAt = now
            }).ToArray();
            if (!blocked)
            {
                var asset = await scopedAsset.Include(x => x.Versions).SingleOrDefaultAsync(ct)
                    ?? throw new UnauthorizedAccessException("File is not available.");
                var expected = authority.Versions.ToDictionary(version => version.Id,
                    version => (version.ClassificationRevision, version.ManagedObjectId));
                var versions = asset.Versions.ToArray();
                if (asset.Revision != authority.Revision || versions.Length != expected.Count ||
                    versions.Any(version => !expected.TryGetValue(version.Id, out var current) ||
                        (version.ClassificationRevision, version.ManagedObjectId) != current))
                {
                    throw DeleteAuthorityConflict(target is not null);
                }
                asset.State = FileAssetState.LogicalDeleted;
                asset.DeletedAt = now;
                asset.UpdatedAt = now;
                asset.Revision++;
                foreach (var version in versions)
                {
                    version.Lifecycle = FileVersionLifecycle.LogicalDeleted;
                    version.SearchProjectionAllowed = false;
                    version.EmbeddingAllowed = false;
                    version.UpdatedAt = now;
                    await InvalidateRepresentationsAsync(version, now, ct, rereadRepresentations: true);
                }
                foreach (var record in records) record.State = FileDeletionState.PhysicalDeletePending;
            }
            await dbContext.FileDeletionRecords.AddRangeAsync(records, ct);
            await dbContext.SaveChangesAsync(ct);
            return new(blocked, blocked ? FileDeletionState.DeleteRequested : FileDeletionState.PhysicalDeletePending, records)
            {
                RequestId = target is null ? null : ReadScopedDeleteRequestId(records[0].RequestId)
            };
        }, cancellationToken);

    private async Task<FileDeleteResult?> ReadDeleteReplayAsync(Guid fileId, string requestId, bool scoped, CancellationToken ct)
    {
        var records = await dbContext.FileDeletionRecords.AsNoTracking().Where(x => x.FileAssetId == fileId)
            .OrderBy(x => x.CreatedAt).ToArrayAsync(ct);
        if (records.Length == 0) return null;
        if (records.Any(x => x.RequestId != requestId))
        {
            if (scoped) throw DeleteAuthorityConflict(scoped: true);
            throw new InvalidOperationException("A governed deletion lifecycle already exists for this file.");
        }
        var state = records.Any(x => x.State == FileDeletionState.DeleteRequested)
            ? FileDeletionState.DeleteRequested
            : records.OrderByDescending(x => x.State).First().State;
        return new(state == FileDeletionState.DeleteRequested, state, records)
        {
            RequestId = scoped ? ReadScopedDeleteRequestId(records[0].RequestId) : null
        };
    }

    private async Task EnsureScopedDeleteAccessAsync(ContextHubRequestActor actor, FileAsset asset, string project, CancellationToken ct)
    {
        if (asset.Versions.Any(version => version.Classification == FileClassification.Quarantined))
            ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.SecurityManage);
        var rights = await foundation.EvaluateAsync(project, actor.UserId!.Value.ToString("D"),
            ["metadata", "delete"], "File", asset.Id.ToString("D"), ct);
        if (rights.Decisions.Count != 2 || !rights.Decisions.Any(item => item is { Right: "metadata", Allowed: true }) ||
            !rights.Decisions.Any(item => item is { Right: "delete", Allowed: true }))
            throw new UnauthorizedAccessException("File deletion is not available.");
    }

    private static FileDeleteTarget ValidateDeleteTarget(FileDeleteRequest request)
    {
        var target = request.Target!;
        var project = target.ProjectId?.Trim();
        var reason = request.Reason?.Trim();
        var requestId = request.RequestId?.Trim();
        if (request.FileId == Guid.Empty || target.LatestVersionId == Guid.Empty || target.ClassificationRevision <= 0 ||
            string.IsNullOrWhiteSpace(project) || project.Length > 512 || project.Any(char.IsControl) ||
            project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(reason) || reason.Length > 1000 ||
            reason.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')) ||
            string.IsNullOrWhiteSpace(requestId) || requestId.Length > 200 || requestId.Any(char.IsControl))
            throw new ArgumentException("An explicit file deletion target, reason and request identity are required.");
        return target with { ProjectId = project };
    }

    private const string ScopedDeleteRequestPrefix = "scoped-file-delete:v1:";
    private const int ScopedDeleteHashLength = 64;

    private static string BuildScopedDeleteRequestId(ContextHubRequestActor actor, Guid fileId, FileDeleteTarget target, string reason, string requestId)
    {
        var hash = Hash(JsonSerializer.Serialize(new
        {
            actor.TenantId,
            actor.UserId,
            FileId = fileId,
            Project = ProjectContext.IdentityKey(target.ProjectId),
            target.LatestVersionId,
            target.ClassificationRevision,
            Reason = reason,
            RequestId = requestId
        }));
        // A scoped receipt key is outside the legacy request-id length boundary.
        return $"{ScopedDeleteRequestPrefix}{hash}:{requestId}".PadRight(201);
    }

    private static string ReadScopedDeleteRequestId(string storedRequestId)
        => storedRequestId[(ScopedDeleteRequestPrefix.Length + ScopedDeleteHashLength + 1)..].TrimEnd();

    private async Task<Guid[]> ReadDeleteObjectIdsAsync(IEnumerable<FileVersion> versions, Guid[] versionIds, CancellationToken ct)
    {
        var representations = await dbContext.FileRepresentations.AsNoTracking()
            .Where(representation => versionIds.Contains(representation.FileVersionId) && representation.ManagedObjectId.HasValue)
            .Select(representation => representation.ManagedObjectId!.Value).Distinct().ToArrayAsync(ct);
        return versions.Select(version => version.ManagedObjectId).Concat(representations).Distinct().Order().ToArray();
    }

    private static DbUpdateConcurrencyException DeleteAuthorityConflict(bool scoped)
        => scoped ? new FileDeleteConflictException() : new DbUpdateConcurrencyException("The file changed before deletion could be recorded.");

    public async Task<IReadOnlyList<ManagedFileSearchResult>> SearchAsync(string projectId, string query, int limit, CancellationToken cancellationToken)
    {
        var actor = RequireActor(SecurityScopes.MemoryRead);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var normalizedProject = ProjectContext.Normalize(projectId);
        ActorAuthorization.EnsureProjectAllowed(actor, normalizedProject, write: false);
        var term = RequireText(query, nameof(query), 500);
        var normalizedTerm = term.ToLowerInvariant();
        var boundedLimit = Math.Clamp(limit, 1, 100);
        var candidates = await ScopeByAsset(dbContext.FileVersions.Include(x => x.FileAsset), actor)
            .Join(dbContext.FileSearchProjections, version => version.Id, projection => projection.FileVersionId, (version, projection) => new { version, projection })
            .Where(x => Memory.Application.ProjectContext.Matches(x.version.FileAsset!.ProjectId, normalizedProject) &&
                        x.version.FileAsset.State != FileAssetState.LogicalDeleted && x.version.Lifecycle == FileVersionLifecycle.Ready &&
                        !x.version.NeedsRescan && x.version.SearchProjectionAllowed &&
                        x.projection.ContentSearchEnabled && x.projection.InvalidatedAt == null &&
                        x.projection.ClassificationRevision == x.version.ClassificationRevision &&
                        x.projection.Classification == x.version.Classification &&
                        x.version.Classification <= FileClassification.Sensitive &&
                        (x.version.FileAsset.LogicalFileName.ToLower().Contains(normalizedTerm) || x.projection.RedactedText.ToLower().Contains(normalizedTerm)))
            .OrderByDescending(x => x.version.UpdatedAt)
            .Take(boundedLimit * 3)
            .ToArrayAsync(cancellationToken);
        var results = new List<ManagedFileSearchResult>(boundedLimit);
        var principal = actor.UserId?.ToString("D") ?? actor.Username;
        foreach (var candidate in candidates)
        {
            var effective = await foundation.EvaluateAsync(normalizedProject, principal, ["searchindex"], "File", candidate.version.FileAssetId.ToString("D"), cancellationToken);
            if (!effective.Decisions.Single().Allowed) continue;
            results.Add(new(candidate.version.FileAssetId, candidate.version.Id, candidate.version.FileAsset!.LogicalFileName, normalizedProject, candidate.version.Classification,
                candidate.version.Classification == FileClassification.Sensitive ? string.Empty : candidate.projection.RedactedText));
            if (results.Count == boundedLimit) break;
        }
        return results;
    }

    public async Task<IReadOnlyList<ManagedFileInventoryResult>> ListAsync(string projectId, int limit, CancellationToken cancellationToken)
    {
        var actor = RequireActor(SecurityScopes.MemoryRead);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var normalizedProject = ProjectContext.Normalize(projectId);
        ActorAuthorization.EnsureProjectAllowed(actor, normalizedProject, write: false);
        var boundedLimit = Math.Clamp(limit, 1, 100);
        var assets = await Scope(dbContext.FileAssets.AsNoTracking(), actor)
            .Include(x => x.Relations)
            .Include(x => x.Versions)
                .ThenInclude(x => x.Findings)
            .Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, normalizedProject) && x.State != FileAssetState.LogicalDeleted)
            .OrderByDescending(x => x.UpdatedAt)
            .Take(boundedLimit * 3)
            .ToArrayAsync(cancellationToken);
        var principal = actor.UserId?.ToString("D") ?? actor.Username;
        var results = new List<ManagedFileInventoryResult>(boundedLimit);
        foreach (var asset in assets)
        {
            var version = asset.Versions
                .Where(x => x.Lifecycle != FileVersionLifecycle.LogicalDeleted)
                .OrderByDescending(x => x.VersionNumber)
                .FirstOrDefault();
            if (version is null) continue;
            var effective = await foundation.EvaluateAsync(normalizedProject, principal, ["metadata"], "File", asset.Id.ToString("D"), cancellationToken);
            if (!effective.Decisions.Single().Allowed) continue;
            var openFindings = version.Findings.Where(x => x.Disposition is SecurityFindingDisposition.Open or SecurityFindingDisposition.Confirmed).ToArray();
            results.Add(new ManagedFileInventoryResult(
                asset.Id,
                version.Id,
                asset.LogicalFileName,
                normalizedProject,
                asset.State,
                version.VersionNumber,
                version.Lifecycle,
                version.Classification,
                version.ClassificationRevision,
                version.NeedsRescan,
                version.LastScanAt,
                openFindings.Length,
                openFindings.Length == 0 ? null : openFindings.Max(x => x.Severity),
                asset.Relations.Count(relation => relation.Kind != FileRelationKind.ParentFile),
                version.UpdatedAt));
            if (results.Count == boundedLimit) break;
        }
        return results;
    }

    private static bool RequiresScannedContent(FileOperation operation)
        => operation is FileOperation.Read or FileOperation.Download or FileOperation.Extract or FileOperation.Ocr or
            FileOperation.Embed or FileOperation.SearchIndex or FileOperation.AutoShare or FileOperation.CrossProjectShare;

    private static bool IsContentReady(FileVersion version)
        => version.Lifecycle == FileVersionLifecycle.Ready && !version.NeedsRescan;

    private async Task<FileVersion> LoadVersionAsync(Guid id, ContextHubRequestActor actor, CancellationToken cancellationToken,
        bool track = true, bool requireUploaderForUnassigned = false)
    {
        var versions = dbContext.FileVersions.Include(x => x.FileAsset);
        var query = track ? versions.Include(x => x.Representations) : versions.AsNoTracking();
        query = ScopeByAsset(query, actor);
        if (requireUploaderForUnassigned)
        {
            var identifiedUploader = actor.IsAuthenticated && actor.HasUser && actor.UserId != Guid.Empty;
            query = query.Where(version => version.FileAsset!.ProjectId != null ||
                (identifiedUploader && version.FileAsset.OwnerUserId == actor.UserId));
        }

        var version = await query.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        return version ?? throw new UnauthorizedAccessException("File version is not available.");
    }

    private async Task InvalidateRepresentationsAsync(FileVersion version, DateTimeOffset now, CancellationToken cancellationToken,
        bool rereadRepresentations = false)
    {
        var representations = !rereadRepresentations && version.Representations.Count > 0
            ? version.Representations.ToArray()
            : await dbContext.FileRepresentations.Where(x => x.FileVersionId == version.Id && x.InvalidatedAt == null).ToArrayAsync(cancellationToken);
        foreach (var representation in representations.Where(x => x.InvalidatedAt is null)) representation.InvalidatedAt = now;
        var projection = await dbContext.FileSearchProjections.SingleOrDefaultAsync(x => x.FileVersionId == version.Id, cancellationToken);
        if (projection is not null)
        {
            projection.ContentSearchEnabled = false;
            projection.EmbeddingEnabled = false;
            projection.RedactedText = string.Empty;
            projection.InvalidatedAt = now;
            projection.UpdatedAt = now;
        }
    }

    private async Task UpsertSearchProjectionAsync(FileVersion version, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var projection = await dbContext.FileSearchProjections.SingleOrDefaultAsync(x => x.FileVersionId == version.Id, cancellationToken);
        var isNew = projection is null;
        projection ??= new FileSearchProjection { FileVersionId = version.Id };
        projection.ProjectId = version.FileAsset?.ProjectId ?? string.Empty;
        projection.Classification = version.Classification;
        projection.ClassificationRevision = version.ClassificationRevision;
        projection.ContentSearchEnabled = version.SearchProjectionAllowed;
        projection.EmbeddingEnabled = version.EmbeddingAllowed;
        projection.RedactedText = string.Empty;
        projection.UpdatedAt = now;
        projection.InvalidatedAt = version.SearchProjectionAllowed ? null : now;
        if (isNew) await dbContext.FileSearchProjections.AddAsync(projection, cancellationToken);
    }

    private async Task RecordAccessAsync(FileVersion version, ContextHubRequestActor actor, FileOperation operation, string purpose, bool allowed, string reason, CancellationToken cancellationToken)
    {
        await dbContext.FileAccessEvents.AddAsync(new FileAccessEvent
        {
            FileAssetId = version.FileAssetId,
            FileVersionId = version.Id,
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = version.FileAsset?.ProjectId ?? string.Empty,
            ActorId = ActorId(actor),
            Operation = operation,
            Purpose = purpose.Length > 200 ? purpose[..200] : purpose,
            Allowed = allowed,
            ReasonCode = reason,
            CreatedAt = clock.UtcNow
        }, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private ContextHubRequestActor RequireActor(string scope)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, scope);
        return actor;
    }

    private static IQueryable<T> Scope<T>(IQueryable<T> query, ContextHubRequestActor actor) where T : class
        => !actor.HasUser ? query : actor.IsServiceActor || actor.IsAdmin
            ? query.Where(x => EF.Property<Guid?>(x, "TenantId") == actor.TenantId)
            : query.Where(x => EF.Property<Guid?>(x, "TenantId") == actor.TenantId && EF.Property<Guid?>(x, "OwnerUserId") == actor.UserId);

    private static IQueryable<FileVersion> ScopeByAsset(IQueryable<FileVersion> query, ContextHubRequestActor actor)
        => !actor.HasUser ? query : actor.IsServiceActor || actor.IsAdmin
            ? query.Where(x => x.FileAsset!.TenantId == actor.TenantId)
            : query.Where(x => x.FileAsset!.TenantId == actor.TenantId && x.FileAsset.OwnerUserId == actor.UserId);

    private static ManagedFileCreateResult Result(ManagedFileCreateOutcome outcome, Guid fileId, FileVersion version, IReadOnlyList<Guid> candidates, bool reused)
        => new(outcome, fileId, version.Id, version.VersionNumber, version.Classification, version.Lifecycle, candidates, reused);

    private static (string ScannerSetVersion, string SecurityPolicyVersion,
        Dictionary<(string RuleId, string EvidenceHash), FileSecurityFindingDraft> Findings, IReadOnlySet<string> CompletedRules)
        ReadAssessmentInput(FileSecurityAssessment assessment)
    {
        try
        {
            var scanner = RequireAssessmentText(assessment.ScannerSetVersion, nameof(assessment.ScannerSetVersion), 100);
            var policy = RequireAssessmentText(assessment.SecurityPolicyVersion, nameof(assessment.SecurityPolicyVersion), 100);
            var submittedFindings = assessment.Findings ?? throw new InvalidOperationException("Findings are required.");
            var submittedCompletedRules = assessment.CompletedScannerRuleIds ?? [];
            if (submittedFindings.Count > 256 || submittedCompletedRules.Count > 1024)
                throw new InvalidOperationException("The assessment exceeds the findings or completed rules limit.");

            var findings = new Dictionary<(string RuleId, string EvidenceHash), FileSecurityFindingDraft>();
            foreach (var finding in submittedFindings)
            {
                var normalized = ValidateFinding(finding);
                var key = (normalized.ScannerRuleId, normalized.EvidenceHash);
                if (!findings.TryAdd(key, normalized) && findings[key] != normalized)
                    throw new InvalidOperationException("Duplicate findings disagree.");
            }
            var completedRules = submittedCompletedRules
                .Select(rule => RequireAssessmentText(rule, nameof(assessment.CompletedScannerRuleIds), 200))
                .ToHashSet(StringComparer.Ordinal);
            return (scanner, policy, findings, completedRules);
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidFileSecurityAssessmentException(error.Message, error);
        }
    }

    private static FileSecurityFindingDraft ValidateFinding(FileSecurityFindingDraft? finding)
    {
        if (finding?.RedactedEvidence is null || finding.RedactedEvidence.Contains('\0') ||
            !Enum.IsDefined(finding.Category) || !Enum.IsDefined(finding.Severity))
            throw new InvalidOperationException("Finding fields are invalid.");

        return finding with
        {
            ScannerRuleId = RequireAssessmentText(finding.ScannerRuleId, nameof(finding.ScannerRuleId), 200),
            ScannerVersion = RequireAssessmentText(finding.ScannerVersion, nameof(finding.ScannerVersion), 100),
            EvidenceHash = NormalizeHash(finding.EvidenceHash),
            RedactedEvidence = finding.RedactedEvidence.Length > 512 ? finding.RedactedEvidence[..512] : finding.RedactedEvidence,
            Confidence = Math.Clamp(finding.Confidence, 0m, 1m)
        };
    }

    private static string RequireAssessmentText(string? value, string name, int maxLength)
    {
        var text = RequireText(value, name, maxLength);
        if (text.Contains('\0')) throw new InvalidOperationException("Assessment text contains a null character.");
        return text;
    }

    internal static string NormalizeFileName(string value)
        => value.Trim().Normalize(NormalizationForm.FormKC).ToLowerInvariant();

    private static string NormalizeContentType(string value)
    {
        var normalized = value?.Split(';', 2)[0].Trim().ToLowerInvariant() ?? string.Empty;
        return string.IsNullOrWhiteSpace(normalized) || normalized.Length > 200 ? "application/octet-stream" : normalized;
    }

    private static string NormalizeHash(string value)
    {
        var normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Length != 64 || normalized.Any(ch => !Uri.IsHexDigit(ch))) throw new InvalidOperationException("SHA-256 value is invalid.");
        return normalized;
    }

    private static string RequireText(string? value, string name, int maxLength)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length == 0 || normalized.Length > maxLength) throw new InvalidOperationException($"{name} is required and must not exceed {maxLength} characters.");
        return normalized;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string ActorId(ContextHubRequestActor actor) => actor.UserId?.ToString("D") ?? actor.Username;
}

public static class FileSecurityPolicy
{
    public static FileClassification Classify(IReadOnlyList<FileSecurityFindingDraft> findings, bool scannerAvailable = true, bool parserSupported = true)
    {
        if (!scannerAvailable) return FileClassification.Restricted;
        if (findings.Any(x => x.Severity == SecurityFindingSeverity.Critical &&
            x.Category is SecurityFindingCategory.Malware or SecurityFindingCategory.ArchiveBomb or SecurityFindingCategory.EmbeddedPayload or
                SecurityFindingCategory.ScanFailure or SecurityFindingCategory.Macro or SecurityFindingCategory.PolicyViolation))
            return FileClassification.Quarantined;
        if (!parserSupported) return FileClassification.Restricted;
        if (findings.Any(x => x.Category is SecurityFindingCategory.PrivateKey or SecurityFindingCategory.Token or SecurityFindingCategory.CredentialSecret)) return FileClassification.Restricted;
        if (findings.Any(x => x.Category == SecurityFindingCategory.Pii && x.Severity >= SecurityFindingSeverity.High)) return FileClassification.Restricted;
        if (findings.Any(x => x.Severity >= SecurityFindingSeverity.High && x.Category is SecurityFindingCategory.Executable or SecurityFindingCategory.ContentTypeMismatch or SecurityFindingCategory.PolicyViolation)) return FileClassification.Restricted;
        return findings.Count == 0 ? FileClassification.Normal : FileClassification.Sensitive;
    }

    public static FileOperationDecision Authorize(FileClassification classification, FileOperation operation, string purpose, bool securityAuthority)
    {
        if (classification == FileClassification.Quarantined)
        {
            var allowed = securityAuthority && operation is FileOperation.SecurityRescan or FileOperation.SecurityRelease or FileOperation.Delete;
            return new(allowed, allowed ? "SecurityAuthorityOnly" : "QuarantineDenied", classification, 0);
        }
        if (classification == FileClassification.Restricted)
        {
            if (operation is FileOperation.Embed or FileOperation.SearchIndex or FileOperation.AutoShare) return new(false, "RestrictedProjectionDenied", classification, 0);
            if (operation is FileOperation.Read or FileOperation.Download && string.IsNullOrWhiteSpace(purpose)) return new(false, "ExplicitPurposeRequired", classification, 0);
            if (operation is FileOperation.Extract or FileOperation.Ocr && !securityAuthority) return new(false, "ControlledServiceRequired", classification, 0);
            if (operation == FileOperation.CrossProjectShare && !securityAuthority) return new(false, "HighRiskApprovalRequired", classification, 0);
        }
        if (classification == FileClassification.Sensitive && operation is FileOperation.AutoShare) return new(false, "SensitiveAutoShareDisabled", classification, 0);
        return new(true, "ClassificationAllowed", classification, 0);
    }
}

public sealed class ManagedFileContentScanner
{
    private static readonly Regex EmailPattern = new(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public FileSecurityAssessment Scan(ReadOnlySpan<byte> content, string contentType, string scannerVersion, string policyVersion)
    {
        var bytes = content.ToArray();
        var text = Encoding.UTF8.GetString(bytes);
        var findings = new List<FileSecurityFindingDraft>();
        AddIf(text.Contains("EICAR-STANDARD-ANTIVIRUS-TEST-FILE", StringComparison.Ordinal), "malware-eicar", SecurityFindingCategory.Malware, SecurityFindingSeverity.Critical, findings, bytes, scannerVersion);
        AddIf(text.Contains("-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal) || text.Contains("-----BEGIN OPENSSH PRIVATE KEY-----", StringComparison.Ordinal), "private-key", SecurityFindingCategory.PrivateKey, SecurityFindingSeverity.High, findings, bytes, scannerVersion);
        AddIf(text.Contains("password=", StringComparison.OrdinalIgnoreCase), "credential-password", SecurityFindingCategory.CredentialSecret, SecurityFindingSeverity.High, findings, bytes, scannerVersion);
        AddIf(text.Contains("token=", StringComparison.OrdinalIgnoreCase) || text.Contains("authorization: bearer", StringComparison.OrdinalIgnoreCase), "credential-token", SecurityFindingCategory.Token, SecurityFindingSeverity.High, findings, bytes, scannerVersion);
        var emails = EmailPattern.Matches(text).Count;
        if (emails > 0) Add("pii-email", SecurityFindingCategory.Pii, emails >= 5 ? SecurityFindingSeverity.High : SecurityFindingSeverity.Medium, findings, bytes, scannerVersion);
        AddIf(text.Contains("ARCHIVE_BOMB", StringComparison.OrdinalIgnoreCase) || text.Contains("ARCHIVE_DEPTH=10", StringComparison.OrdinalIgnoreCase), "archive-bomb", SecurityFindingCategory.ArchiveBomb, SecurityFindingSeverity.Critical, findings, bytes, scannerVersion);
        AddIf(text.Contains("EMBEDDED_ACTIVE_PAYLOAD", StringComparison.OrdinalIgnoreCase), "embedded-payload", SecurityFindingCategory.EmbeddedPayload, SecurityFindingSeverity.Critical, findings, bytes, scannerVersion);
        if (text.Contains("UNSIGNED_MACRO", StringComparison.OrdinalIgnoreCase)) Add("macro-unsigned", SecurityFindingCategory.Macro, SecurityFindingSeverity.High, findings, bytes, scannerVersion);
        else if (text.Contains("SIGNED_MACRO", StringComparison.OrdinalIgnoreCase)) Add("macro-signed", SecurityFindingCategory.Macro, SecurityFindingSeverity.Medium, findings, bytes, scannerVersion);
        if (bytes.Length >= 2 && bytes[0] == (byte)'M' && bytes[1] == (byte)'Z' && !contentType.Contains("executable", StringComparison.OrdinalIgnoreCase)) Add("content-type-mismatch", SecurityFindingCategory.ContentTypeMismatch, SecurityFindingSeverity.High, findings, bytes, scannerVersion);
        return new(true, true, scannerVersion, policyVersion, findings);
    }

    private static void AddIf(bool condition, string rule, SecurityFindingCategory category, SecurityFindingSeverity severity, List<FileSecurityFindingDraft> findings, byte[] content, string scannerVersion)
    {
        if (condition) Add(rule, category, severity, findings, content, scannerVersion);
    }

    private static void Add(string rule, SecurityFindingCategory category, SecurityFindingSeverity severity, List<FileSecurityFindingDraft> findings, byte[] content, string scannerVersion)
        => findings.Add(new(rule, category, severity, 1m, scannerVersion, Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), $"{category}:{severity}"));
}

public interface IManagedFileDeletionReconciler
{
    Task<int> RunAsync(CancellationToken cancellationToken);
}

public interface IManagedFileProjectionReconciler
{
    Task<ManagedFileProjectionReconciliationResult> RunAsync(CancellationToken cancellationToken);
}

public sealed record ManagedFileProjectionReconciliationResult(int Repaired, int Deferred, int Failed)
{
    public bool IsComplete => Deferred == 0 && Failed == 0;
}

public sealed class ManagedFileProjectionReconciler(IApplicationDbContext dbContext, IClock clock) : IManagedFileProjectionReconciler
{
    private const int ProjectionPageSize = 64;

    public async Task<ManagedFileProjectionReconciliationResult> RunAsync(CancellationToken cancellationToken)
    {
        var stale = from projection in dbContext.FileSearchProjections.AsNoTracking()
                    join version in dbContext.FileVersions.AsNoTracking() on projection.FileVersionId equals version.Id
                    let ready = version.FileAsset!.State != FileAssetState.LogicalDeleted && version.Lifecycle == FileVersionLifecycle.Ready &&
                                !version.NeedsRescan && (version.Classification == FileClassification.Normal || version.Classification == FileClassification.Sensitive)
                    let searchEnabled = ready && version.SearchProjectionAllowed
                    let embeddingEnabled = ready && version.EmbeddingAllowed
                    where projection.ClassificationRevision != version.ClassificationRevision || projection.Classification != version.Classification ||
                          projection.ContentSearchEnabled != searchEnabled || projection.EmbeddingEnabled != embeddingEnabled ||
                          (projection.InvalidatedAt == null) != searchEnabled || (!searchEnabled && projection.RedactedText != string.Empty)
                    select new { Projection = projection, version.Classification, version.ClassificationRevision, SearchEnabled = searchEnabled, EmbeddingEnabled = embeddingEnabled };

        var staleIds = stale.Select(row => row.Projection.FileVersionId);
        var upper = await staleIds.OrderByDescending(id => id).Select(id => (Guid?)id).FirstOrDefaultAsync(cancellationToken);
        if (upper is not Guid lastId) return new(0, 0, 0);

        var candidates = staleIds.Where(id => id.CompareTo(lastId) <= 0);
        Guid? cursor = null;
        var repaired = 0;
        var deferred = 0;
        var failed = 0;
        while (true)
        {
            var remaining = cursor is Guid after ? candidates.Where(id => id.CompareTo(after) > 0) : candidates;
            var page = await remaining.OrderBy(id => id).Take(ProjectionPageSize).ToArrayAsync(cancellationToken);
            foreach (var versionId in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var outcome = await RepairAsync(versionId);
                    if (outcome.HasValue) repaired += outcome.Value;
                    else deferred++;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                    exception is DbException or DbUpdateException or TimeoutException)
                {
                    // A failed repair has no confirmed commit; the next sweep checks the persisted state.
                    failed++;
                }
            }

            if (page.Length < ProjectionPageSize) return new(repaired, deferred, failed);
            cursor = page[^1];
        }

        async Task<int?> RepairAsync(Guid versionId)
        {
            await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            if (!transaction.OwnsTransaction)
                throw new InvalidOperationException("File projection repair requires an independent transaction.");

            if (!await dbContext.TryAcquireTransactionLockAsync($"file-security:{versionId}", cancellationToken)) return null;
            var row = await stale.SingleOrDefaultAsync(value => value.Projection.FileVersionId == versionId, cancellationToken);
            if (row is null) return 0;

            var projection = row.Projection;
            var now = clock.UtcNow;
            var text = row.SearchEnabled && projection.ContentSearchEnabled && projection.InvalidatedAt is null &&
                projection.Classification == row.Classification &&
                projection.ClassificationRevision == row.ClassificationRevision ? projection.RedactedText : string.Empty;
            DateTimeOffset? invalidatedAt = row.SearchEnabled ? null : projection.InvalidatedAt ?? now;
            var updated = await dbContext.FileSearchProjections.Where(value => value.FileVersionId == versionId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(value => value.Classification, row.Classification)
                    .SetProperty(value => value.ClassificationRevision, row.ClassificationRevision)
                    .SetProperty(value => value.ContentSearchEnabled, row.SearchEnabled)
                    .SetProperty(value => value.EmbeddingEnabled, row.EmbeddingEnabled)
                    .SetProperty(value => value.RedactedText, text)
                    .SetProperty(value => value.InvalidatedAt, invalidatedAt)
                    .SetProperty(value => value.UpdatedAt, now), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return updated;
        }
    }
}

public sealed class ManagedFileDeletionReconciler(
    IApplicationDbContext dbContext,
    IManagedObjectStore objectStore,
    IClock clock,
    IOptions<ManagedTransferOptions> options) : IManagedFileDeletionReconciler
{
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.LegacyPhysicalReclamationEnabled) return 0;

        var now = clock.UtcNow;
        var pending = await dbContext.FileDeletionRecords.Where(x => x.State == FileDeletionState.PhysicalDeletePending).ToArrayAsync(cancellationToken);
        var completed = 0;
        foreach (var record in pending)
        {
            if (record.LegalHold || record.ReferenceBlocked || record.RetainUntil > now) continue;
            var hasLiveReference = await dbContext.FileVersions.AnyAsync(
                x => x.ManagedObjectId == record.ManagedObjectId && x.Lifecycle != FileVersionLifecycle.LogicalDeleted,
                cancellationToken);
            if (hasLiveReference) continue;
            var managedObject = await dbContext.ManagedObjects.SingleOrDefaultAsync(x => x.Id == record.ManagedObjectId, cancellationToken);
            if (managedObject is null) continue;
            if (managedObject.State == ManagedObjectState.Tombstoned)
            {
                record.State = FileDeletionState.PrimaryDeleted;
                record.PrimaryDeletedAt ??= managedObject.TombstonedAt ?? now;
                record.UpdatedAt = now;
                completed++;
                continue;
            }
            try
            {
                await objectStore.DeleteObjectAsync(managedObject.StorageId, cancellationToken);
                managedObject.State = ManagedObjectState.Tombstoned;
                managedObject.TombstonedAt = now;
                managedObject.UpdatedAt = now;
                record.AttemptCount++;
                record.State = FileDeletionState.PrimaryDeleted;
                record.PrimaryDeletedAt = now;
                record.UpdatedAt = now;
                completed++;
            }
            catch (IOException)
            {
                record.AttemptCount++;
                record.UpdatedAt = now;
            }
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        return completed;
    }
}
