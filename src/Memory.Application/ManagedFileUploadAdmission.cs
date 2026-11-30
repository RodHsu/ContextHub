using System.Security.Cryptography;
using System.Text;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Memory.Application;

public enum ManagedFileUploadAdmissionOutcome
{
    UploadRequired,
    ExactDuplicate,
    RequiresSemanticPurposeDecision
}

public sealed record AdmitManagedFileUploadRequest(
    string ProjectId,
    string FileName,
    string PlaintextSha256,
    long PlaintextLength,
    string Purpose,
    string IdempotencyKey,
    string? AgentId = null,
    Guid? ExecutionId = null);

public sealed record ManagedFileUploadAdmissionResult(
    ManagedFileUploadAdmissionOutcome Outcome,
    Guid? FileId = null,
    Guid? FileVersionId = null,
    ManagedTransferSessionResult? Upload = null);

public sealed class ManagedFileUploadAdmissionConsumedException()
    : InvalidOperationException("The upload admission request already created a transfer.");

public interface IManagedFileUploadAdmissionService
{
    Task<ManagedFileUploadAdmissionResult> AdmitAsync(AdmitManagedFileUploadRequest request, CancellationToken cancellationToken);
}

public sealed class ManagedFileUploadAdmissionService(
    IApplicationDbContext dbContext,
    IRequestActorAccessor actorAccessor,
    IPlatformFoundationStore foundation,
    IManagedTransferService transfers,
    IOptions<ManagedTransferOptions> options,
    TimeProvider? timeProvider = null) : IManagedFileUploadAdmissionService
{
    private const int CandidateBatchSize = 64;

    public async Task<ManagedFileUploadAdmissionResult> AdmitAsync(AdmitManagedFileUploadRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        if (actor.TenantId is not Guid tenantId || actor.UserId is not Guid ownerId)
            throw new UnauthorizedAccessException("A tenant and owner scoped actor is required.");

        var project = ProjectContext.Normalize(BoundedText(request.ProjectId, 512));
        if (ProjectContext.Matches(project, ProjectContext.DefaultProjectId) ||
            project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal))
            throw new ArgumentException("An explicit project is required.");
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);

        var name = ManagedFileService.NormalizeFileName(BoundedText(request.FileName, 512));
        var purpose = BoundedText(request.Purpose, 200);
        var digest = BoundedText(request.PlaintextSha256, 64).ToLowerInvariant();
        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit) || request.PlaintextLength <= 0 ||
            request.PlaintextLength > options.Value.NormalizedMaxObjectBytes)
            throw new ArgumentException("Valid content identity and transfer length are required.");

        // Use the existing transfer operation receipt without making the bearer recoverable.
        var requestId = BoundedText(request.IdempotencyKey, 200);
        var transferKey = "file-upload-admission:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(requestId)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        return await dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await dbContext.AcquireTransactionLockAsync($"{transferKey}:{tenantId:D}:{ownerId:D}:{ProjectContext.IdentityKey(project)}", ct);
            var used = await dbContext.ManagedTransferSessions.AsNoTracking()
                .Where(session => session.TenantId == tenantId && session.OwnerUserId == ownerId &&
                    session.Operation == ManagedTransferOperation.Upload && ProjectContext.Matches(session.ProjectId, project))
                .AnyAsync(session => session.Operations.Any(receipt => receipt.RequestId == transferKey), ct);
            if (used) throw new ManagedFileUploadAdmissionConsumedException();

            if (actor.HasScope(SecurityScopes.MemoryRead))
            {
                var existing = await FindAuthorizedMatchAsync(actor, project, name, digest, request.PlaintextLength, purpose, ct);
                if (existing is not null) return existing;
            }

            var upload = await transfers.CreateUploadAsync(new(project, request.PlaintextLength, purpose, transferKey,
                request.AgentId, request.ExecutionId), ct);
            return new ManagedFileUploadAdmissionResult(ManagedFileUploadAdmissionOutcome.UploadRequired, Upload: upload);
        }, operation.Token);
    }

    private async Task<ManagedFileUploadAdmissionResult?> FindAuthorizedMatchAsync(ContextHubRequestActor actor, string project,
        string name, string digest, long length, string purpose, CancellationToken ct)
    {
        var candidates = from version in dbContext.FileVersions.AsNoTracking()
                         join asset in dbContext.FileAssets.AsNoTracking() on version.FileAssetId equals asset.Id
                         join content in dbContext.ManagedObjects.AsNoTracking() on version.ManagedObjectId equals content.Id
                         where asset.TenantId == actor.TenantId && asset.OwnerUserId == actor.UserId &&
                               asset.State == FileAssetState.Active && ProjectContext.Matches(asset.ProjectId, project) &&
                               version.Lifecycle == FileVersionLifecycle.Ready && !version.NeedsRescan &&
                               version.Classification != FileClassification.Quarantined && version.ContentSha256 == digest &&
                               content.TenantId == actor.TenantId && content.OwnerUserId == actor.UserId &&
                               ProjectContext.Matches(content.ProjectId, project) && content.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile &&
                               content.State == ManagedObjectState.Ready && content.PlaintextLength == length && content.PlaintextSha256 == digest
                         select new
                         {
                             version.Id,
                             version.VersionNumber,
                             version.ClassificationRevision,
                             FileId = asset.Id,
                             ObjectId = content.Id,
                             content.EncryptionGeneration,
                             SameName = asset.NormalizedFileName == name
                         };
        var principal = actor.UserId!.Value.ToString("D");
        var offset = 0;
        while (true)
        {
            var page = await candidates.OrderByDescending(row => row.SameName)
                .ThenByDescending(row => row.VersionNumber).ThenBy(row => row.Id)
                .Skip(offset).Take(CandidateBatchSize).ToArrayAsync(ct);
            foreach (var candidate in page)
            {
                var metadata = await foundation.EvaluateAsync(project, principal, ["metadata"], "File", candidate.FileId.ToString("D"), ct);
                if (metadata.Decisions.Count != 1 || metadata.Decisions[0].Right != "metadata" || !metadata.Decisions[0].Allowed) continue;
                if (!await CanDownloadAsync(actor, project, candidate.ObjectId, candidate.Id, purpose, ct)) continue;
                if (!await candidates.AnyAsync(row => row.Id == candidate.Id && row.FileId == candidate.FileId &&
                        row.ObjectId == candidate.ObjectId && row.EncryptionGeneration == candidate.EncryptionGeneration && row.SameName == candidate.SameName &&
                        row.ClassificationRevision == candidate.ClassificationRevision, ct)) continue;

                return candidate.SameName
                    ? new(ManagedFileUploadAdmissionOutcome.ExactDuplicate, candidate.FileId, candidate.Id)
                    : new(ManagedFileUploadAdmissionOutcome.RequiresSemanticPurposeDecision);
            }
            if (page.Length < CandidateBatchSize) return null;
            offset = checked(offset + page.Length);
        }
    }

    private async Task<bool> CanDownloadAsync(ContextHubRequestActor actor, string project, Guid objectId, Guid versionId,
        string purpose, CancellationToken ct)
    {
        try
        {
            await ManagedDownloadAuthorization.AuthorizeAsync(dbContext, foundation, actor, project, objectId, versionId, purpose, ct);
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (KeyNotFoundException) { return false; }
        catch (InvalidOperationException exception) when (exception.Message == "Managed object is not available for transfer.") { return false; }
    }

    private static string BoundedText(string? input, int max)
    {
        var value = input?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > max) throw new ArgumentException("A bounded admission field is required.");
        return value;
    }
}
