using System.Security.Cryptography;
using System.Text.Json;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed record ManagedFileKeyRotationRequest(string ProjectId, string SourceKeyId, string TargetKeyId, int Limit = 16);
public sealed record ApplyManagedFileKeyRotationRequest(
    string ProjectId, string SourceKeyId, string TargetKeyId, Guid RequestId, int Limit = 16);
public sealed record ManagedFileKeyRotationCounts(long Remaining, long Eligible);
public sealed record ManagedFileKeyRotationReceipt(Guid AuditId, int Rewrapped, long Remaining, long Eligible, bool Replayed);

public sealed class ManagedFileKeyRotationRequestConflictException()
    : InvalidOperationException("Key rotation request identity does not match the original request.");

public interface IManagedFileKeyRotationService
{
    Task<ManagedFileKeyRotationCounts> PreviewAsync(ManagedFileKeyRotationRequest request, CancellationToken cancellationToken);
    Task<ManagedFileKeyRotationReceipt> ApplyAsync(ApplyManagedFileKeyRotationRequest request, CancellationToken cancellationToken);
}

public sealed class ManagedFileKeyRotationService(
    IApplicationDbContext db,
    IRequestActorAccessor actors,
    IManagedFileKeyAuthority keys,
    IMaintenanceCoordinator maintenance,
    IClock clock) : IManagedFileKeyRotationService
{
    private const string AuditType = "ManagedFileKeyRotation";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record RecordedBatch(string SourceKeyId, string TargetKeyId, int Limit, int Rewrapped, long Remaining, long Eligible);

    public Task<ManagedFileKeyRotationCounts> PreviewAsync(ManagedFileKeyRotationRequest request, CancellationToken cancellationToken)
    {
        var actor = Authorize(request.ProjectId);
        ValidateKeysAndLimit(request.SourceKeyId, request.TargetKeyId, request.Limit);
        keys.EnsureRotationKeys(request.SourceKeyId, request.TargetKeyId);
        return ReadCountsAsync(Dependencies(actor, ProjectContext.Normalize(request.ProjectId), request.SourceKeyId), cancellationToken);
    }

    public async Task<ManagedFileKeyRotationReceipt> ApplyAsync(
        ApplyManagedFileKeyRotationRequest request, CancellationToken cancellationToken)
    {
        var actor = Authorize(request.ProjectId);
        ValidateKeysAndLimit(request.SourceKeyId, request.TargetKeyId, request.Limit);
        if (request.RequestId == Guid.Empty) throw new ArgumentException("An explicit nonempty request identity is required.");
        var projectId = ProjectContext.Normalize(request.ProjectId);
        await maintenance.EnsureWriteAllowedAsync("managed_file_key_rotation", cancellationToken);

        return await db.ExecuteInTransactionAsync(async ct =>
        {
            await db.AcquireTransactionLockAsync($"managed-file-key-rotation:{actor.TenantId:D}:{ProjectContext.IdentityKey(projectId)}", ct);
            var auditKey = $"{actor.UserId:D}:{request.RequestId:D}";
            var previous = await db.AuthorityOutboxEvents.AsNoTracking().SingleOrDefaultAsync(item =>
                item.TenantId == actor.TenantId && ProjectContext.Matches(item.ProjectId, projectId) &&
                item.AggregateType == AuditType && item.AggregateId == auditKey, ct);
            if (previous is not null)
            {
                var recorded = JsonSerializer.Deserialize<RecordedBatch>(previous.PayloadJson, Json)
                    ?? throw new InvalidDataException("The key rotation receipt cannot be read.");
                if (recorded.SourceKeyId != request.SourceKeyId || recorded.TargetKeyId != request.TargetKeyId ||
                    recorded.Limit != request.Limit)
                    throw new ManagedFileKeyRotationRequestConflictException();

                return Receipt(previous.Id, recorded, replayed: true);
            }

            keys.EnsureRotationKeys(request.SourceKeyId, request.TargetKeyId);
            var dependencies = Dependencies(actor, projectId, request.SourceKeyId);
            var eligible = dependencies.Where(item => !db.ManagedObjectReclaimClaims.Any(claim => claim.ManagedObjectId == item.Id));
            var selected = await eligible.OrderBy(item => item.Id).Select(item => item.Id).Take(request.Limit).ToArrayAsync(ct);
            Array.Sort(selected); // Match the multi-object attachment lock order.
            var rewrapped = 0;
            var now = clock.UtcNow;
            foreach (var id in selected)
            {
                await ManagedObjectLifecycle.LockAsync(db, id, ct);
                var current = await eligible.SingleOrDefaultAsync(item => item.Id == id, ct);
                if (current is null) continue;

                var wrapped = keys.Rewrap(id, current.EncryptionGeneration,
                    new(current.KeyId, current.WrappedDek, current.WrapNonce, current.WrapTag));
                if (wrapped.KeyId != request.TargetKeyId)
                    throw new CryptographicException("The configured managed file key has changed.");

                var affected = await ManagedObjectLifecycle.UpdateWrappedKeyAsync(eligible.Where(item => item.Id == id), current, wrapped, now, ct);
                if (affected != 1) throw new InvalidOperationException("Managed file key rotation lost its locked target.");
                rewrapped++;
            }

            var counts = await ReadCountsAsync(dependencies, ct);
            var batch = new RecordedBatch(request.SourceKeyId, request.TargetKeyId, request.Limit, rewrapped, counts.Remaining, counts.Eligible);
            var audit = new AuthorityOutboxEvent
            {
                TenantId = actor.TenantId,
                ProjectId = projectId,
                Category = "ManagedFiles",
                AggregateType = AuditType,
                AggregateId = auditKey,
                EventType = "KeyRewrapBatch",
                AuthorityRevision = 1,
                SecurityCritical = true,
                PayloadJson = JsonSerializer.Serialize(batch, Json),
                OccurredAt = now
            };
            await db.AuthorityOutboxEvents.AddAsync(audit, ct);
            await db.SaveChangesAsync(ct);
            return Receipt(audit.Id, batch, replayed: false);
        }, cancellationToken);
    }

    private ContextHubRequestActor Authorize(string projectId)
    {
        var actor = actors.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.SecurityManage);
        if (string.IsNullOrWhiteSpace(projectId)) throw new ArgumentException("An explicit project is required.");
        var project = ProjectContext.Normalize(projectId);
        if (ProjectContext.IsShared(project) || ProjectContext.IsUser(project) || project == ProjectContext.AllProjectIdsSentinel)
            throw new ArgumentException("An explicit project is required.");
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        return actor;
    }

    private IQueryable<ManagedObject> Dependencies(ContextHubRequestActor actor, string projectId, string sourceKeyId) =>
        db.ManagedObjects.AsNoTracking().Where(item => item.TenantId == actor.TenantId &&
            ProjectContext.Matches(item.ProjectId, projectId) && item.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile &&
            item.State != ManagedObjectState.Tombstoned && item.KeyId == sourceKeyId);

    private async Task<ManagedFileKeyRotationCounts> ReadCountsAsync(IQueryable<ManagedObject> dependencies, CancellationToken ct) =>
        await dependencies.Select(item => new { Claimed = db.ManagedObjectReclaimClaims.Any(claim => claim.ManagedObjectId == item.Id) })
            .GroupBy(_ => 1)
            .Select(group => new ManagedFileKeyRotationCounts(group.LongCount(), group.LongCount(item => !item.Claimed)))
            .SingleOrDefaultAsync(ct) ?? new(0, 0);

    private static void ValidateKeysAndLimit(string source, string target, int limit)
    {
        if (!ValidKeyId(source) || !ValidKeyId(target) || source == target || limit is < 1 or > 32)
            throw new ArgumentException("Distinct key identifiers and a batch limit between 1 and 32 are required.");
    }

    private static bool ValidKeyId(string? value) =>
        value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static ManagedFileKeyRotationReceipt Receipt(Guid auditId, RecordedBatch batch, bool replayed) =>
        new(auditId, batch.Rewrapped, batch.Remaining, batch.Eligible, replayed);
}
