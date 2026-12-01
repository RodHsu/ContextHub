using System.Data;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.Application;

internal enum ManagedObjectReclaimOutcome
{
    Deferred,
    RetryableFailure,
    Completed
}

internal sealed class ManagedObjectReclaimWorker(
    IServiceScopeFactory scopeFactory,
    IManagedObjectStore objectStore,
    IClock clock)
{
    private static readonly TimeSpan AttemptLease = TimeSpan.FromMinutes(5);

    internal async Task<ManagedObjectReclaimOutcome> ReclaimFilePrimaryAsync(Guid objectId, CancellationToken ct)
    {
        RequireNoAmbientTransaction();

        var (attempt, settled) = await ClaimPrimaryAsync(objectId, ct);
        if (settled) return ManagedObjectReclaimOutcome.Completed;
        if (attempt is null || attempt.Lease.ExpiresAt <= clock.UtcNow) return ManagedObjectReclaimOutcome.Deferred;

        var deleted = await DeleteClaimedObjectAsync(attempt.Content.StorageId, ct);
        return await FinishAttemptAsync(attempt, deleted, ct);
    }

    private async Task<(PrimaryAttempt? Attempt, bool Settled)> ClaimPrimaryAsync(Guid objectId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        RequireOwnTransaction(transaction);
        await ManagedObjectLifecycle.LockAsync(db, objectId, ct);
        var now = clock.UtcNow;
        var authority = await ReadPrimaryAuthorityAsync(db, objectId, now, ct);
        if (authority is null) return (null, false);

        var claim = await db.ManagedObjectReclaimClaims.SingleOrDefaultAsync(x => x.ManagedObjectId == objectId, ct);
        if (authority.Content.State == ManagedObjectState.Tombstoned)
        {
            if (claim is not null) return (null, false);
            SettleReceipts(authority.Pending, authority.Content.TombstonedAt!.Value, now);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (null, true);
        }

        var lease = TakeLease(db, claim, objectId, ManagedObjectReclaimKind.FilePrimary, authority.Content.Generation, now);
        if (lease is null) return (null, false);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (new PrimaryAttempt(authority.Content, lease,
            authority.Pending.Select(ticket => ticket.Id).ToArray()), false);
    }

    private async Task<ManagedObjectReclaimOutcome> FinishAttemptAsync(PrimaryAttempt attempt, bool deleted, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        RequireOwnTransaction(transaction);
        await ManagedObjectLifecycle.LockAsync(db, attempt.Content.Id, ct);
        var now = clock.UtcNow;
        var claim = await db.ManagedObjectReclaimClaims.SingleOrDefaultAsync(x => x.ManagedObjectId == attempt.Content.Id, ct);
        if (claim is null || !MatchesLease(claim, attempt.Lease, now))
            return ManagedObjectReclaimOutcome.Deferred;

        var authority = await ReadPrimaryAuthorityAsync(db, attempt.Content.Id, now, ct);
        if (authority is null || authority.Content != attempt.Content ||
            !authority.Pending.Select(ticket => ticket.Id).SequenceEqual(attempt.TicketIds))
            return ManagedObjectReclaimOutcome.Deferred;

        var witness = authority.Pending[0];
        witness.AttemptCount = checked(witness.AttemptCount + 1);
        witness.UpdatedAt = now;
        if (deleted)
        {
            var item = await db.ManagedObjects.SingleAsync(x => x.Id == attempt.Content.Id, ct);
            item.State = ManagedObjectState.Tombstoned;
            item.TombstonedAt = now;
            item.UpdatedAt = now;
            SettleReceipts(authority.Pending, now, now);
            db.ManagedObjectReclaimClaims.Remove(claim);
        }
        else
        {
            claim.AttemptId = null;
            claim.LeaseExpiresAt = null;
            claim.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return deleted ? ManagedObjectReclaimOutcome.Completed : ManagedObjectReclaimOutcome.RetryableFailure;
    }

    internal async Task<ManagedObjectReclaimOutcome> ReclaimStagedExpiryAsync(Guid objectId, CancellationToken ct)
    {
        RequireNoAmbientTransaction();
        var attempt = await ClaimStagedExpiryAsync(objectId, ct);
        if (attempt is null || attempt.Lease.ExpiresAt <= clock.UtcNow) return ManagedObjectReclaimOutcome.Deferred;

        var deleted = await DeleteClaimedObjectAsync(attempt.Content.StorageId, ct);
        return await FinishStagedExpiryAsync(attempt, deleted, ct);
    }

    private async Task<StagedAttempt?> ClaimStagedExpiryAsync(Guid objectId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        RequireOwnTransaction(transaction);
        await ManagedObjectLifecycle.LockAsync(db, objectId, ct);
        var now = clock.UtcNow;
        var content = await ReadStagedAuthorityAsync(db, objectId, now, ct);
        if (content is null) return null;

        var claim = await db.ManagedObjectReclaimClaims.SingleOrDefaultAsync(x => x.ManagedObjectId == objectId, ct);
        var lease = TakeLease(db, claim, objectId, ManagedObjectReclaimKind.StagedExpiry, content.Generation, now);
        if (lease is null) return null;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new StagedAttempt(content, lease);
    }

    private async Task<ManagedObjectReclaimOutcome> FinishStagedExpiryAsync(StagedAttempt attempt, bool deleted, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        RequireOwnTransaction(transaction);
        var objectId = attempt.Content.Id;
        await ManagedObjectLifecycle.LockAsync(db, objectId, ct);
        var now = clock.UtcNow;
        var claim = await db.ManagedObjectReclaimClaims.SingleOrDefaultAsync(x => x.ManagedObjectId == objectId, ct);
        if (claim is null || !MatchesLease(claim, attempt.Lease, now) ||
            await ReadStagedAuthorityAsync(db, objectId, now, ct) != attempt.Content)
            return ManagedObjectReclaimOutcome.Deferred;

        if (deleted)
        {
            var item = await db.ManagedObjects.SingleAsync(x => x.Id == objectId, ct);
            item.State = ManagedObjectState.Orphaned;
            item.UpdatedAt = now;
            db.ManagedObjectReclaimClaims.Remove(claim);
        }
        else
        {
            claim.AttemptId = null;
            claim.LeaseExpiresAt = null;
            claim.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return deleted ? ManagedObjectReclaimOutcome.Completed : ManagedObjectReclaimOutcome.RetryableFailure;
    }

    private static async Task<StagedContent?> ReadStagedAuthorityAsync(
        IApplicationDbContext db, Guid objectId, DateTimeOffset now, CancellationToken ct)
    {
        var content = await db.ManagedObjects.AsNoTracking()
            .Where(x => x.Id == objectId && x.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile &&
                x.State == ManagedObjectState.Staged && x.StagedUntil <= now && x.TombstonedAt == null)
            .Select(x => new StagedContent(x.Id, x.TenantId, x.OwnerUserId, x.ProjectId, x.StorageId,
                x.EncryptionGeneration, x.StagedUntil))
            .SingleOrDefaultAsync(ct);
        if (content is null || content.Generation <= 0 || !IsDigest(content.StorageId))
            return null;

        // Writers take session then object locks. Read the session under the object lock
        // without taking the session lock in reverse order.
        if (await db.ManagedTransferSessions.AnyAsync(x => x.ManagedObjectId == objectId &&
                x.State == ManagedTransferSessionState.Active && x.ExpiresAt > now, ct) ||
            await db.FileVersions.AnyAsync(x => x.ManagedObjectId == objectId, ct) ||
            await db.FileRepresentations.AnyAsync(x => x.ManagedObjectId == objectId, ct) ||
            await db.FileDeletionRecords.AnyAsync(x => x.ManagedObjectId == objectId, ct))
            return null;

        return content;
    }

    private async Task<bool> DeleteClaimedObjectAsync(string storageId, CancellationToken ct)
    {
        // The lease has committed and its transaction is disposed before provider I/O.
        try
        {
            await objectStore.DeleteObjectAsync(storageId, ct);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static ClaimLease? TakeLease(IApplicationDbContext db, ManagedObjectReclaimClaim? claim, Guid objectId,
        ManagedObjectReclaimKind kind, int generation, DateTimeOffset now)
    {
        if (claim is not null && (claim.Kind != kind || claim.EncryptionGeneration != generation ||
            claim.LeaseExpiresAt > now || claim.UpdatedAt > now))
            return null;

        if (claim is null)
        {
            claim = new ManagedObjectReclaimClaim
            {
                ManagedObjectId = objectId,
                ClaimId = Guid.NewGuid(),
                Kind = kind,
                EncryptionGeneration = generation,
                CreatedAt = now
            };
            db.ManagedObjectReclaimClaims.Add(claim);
        }

        var attemptId = Guid.NewGuid();
        // Bind the exact expiry at PostgreSQL's timestamp precision.
        var expiresAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)) + AttemptLease;
        claim.AttemptId = attemptId;
        claim.LeaseExpiresAt = expiresAt;
        claim.AttemptCount = checked(claim.AttemptCount + 1);
        claim.UpdatedAt = now;
        return new ClaimLease(claim.ClaimId, kind, generation, attemptId, expiresAt);
    }

    private static bool MatchesLease(ManagedObjectReclaimClaim claim, ClaimLease lease, DateTimeOffset now)
        => claim.ClaimId == lease.ClaimId && claim.Kind == lease.Kind && claim.EncryptionGeneration == lease.Generation &&
            claim.AttemptId == lease.AttemptId && claim.LeaseExpiresAt == lease.ExpiresAt && lease.ExpiresAt > now &&
            claim.UpdatedAt <= now;

    private static void RequireNoAmbientTransaction()
    {
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("Managed object reclamation requires an independent transaction.");
    }

    private static async Task<PrimaryAuthority?> ReadPrimaryAuthorityAsync(
        IApplicationDbContext db, Guid objectId, DateTimeOffset now, CancellationToken ct)
    {
        var content = await db.ManagedObjects.AsNoTracking()
            .Where(x => x.Id == objectId && x.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile)
            .Select(x => new PrimaryContent(x.Id, x.TenantId, x.OwnerUserId, x.ProjectId, x.StorageId,
                x.State, x.EncryptionGeneration, x.PlaintextLength, x.PlaintextSha256, x.TombstonedAt))
            .SingleOrDefaultAsync(ct);
        if (content is null || content.TenantId is not Guid tenantId || tenantId == Guid.Empty ||
            content.OwnerUserId is not Guid ownerId || ownerId == Guid.Empty || string.IsNullOrWhiteSpace(content.ProjectId) ||
            content.Generation <= 0 || content.Length <= 0 || !IsDigest(content.Digest) || !IsDigest(content.StorageId) ||
            content.State is not (ManagedObjectState.Ready or ManagedObjectState.Missing or ManagedObjectState.Corrupt or ManagedObjectState.Tombstoned) ||
            (content.State == ManagedObjectState.Tombstoned) != content.TombstonedAt.HasValue || content.TombstonedAt > now)
            return null;
        if (!await db.TenantUsers.AnyAsync(user => user.Id == ownerId && user.TenantId == tenantId, ct)) return null;
        if (await ManagedObjectLifecycle.HasLiveReferenceAsync(db, objectId, ct)) return null;

        var versions = await db.FileVersions.AsNoTracking().Where(x => x.ManagedObjectId == objectId)
            .Select(x => new { x.FileAssetId, x.ContentSha256, x.SearchProjectionAllowed, x.EmbeddingAllowed }).ToArrayAsync(ct);
        if (versions.Length == 0 || versions.Any(version => version.ContentSha256 != content.Digest ||
                version.SearchProjectionAllowed || version.EmbeddingAllowed))
            return null;
        var versionAssets = versions.Select(version => version.FileAssetId).Distinct().ToArray();
        var tickets = await db.FileDeletionRecords.Where(x => x.ManagedObjectId == objectId)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArrayAsync(ct);
        if (tickets.Any(ticket => !versionAssets.Contains(ticket.FileAssetId) || string.IsNullOrWhiteSpace(ticket.RequestId) ||
                string.IsNullOrWhiteSpace(ticket.Reason) || ticket.LegalHold ||
                ticket.ReferenceBlocked || ticket.RetainUntil > now || !IsValidTicket(ticket, content.State)) ||
            versionAssets.Any(asset => !tickets.Any(ticket => ticket.FileAssetId == asset)))
            return null;
        var pending = tickets.Where(ticket => ticket.State == FileDeletionState.PhysicalDeletePending).ToArray();
        if (pending.Length == 0) return null;

        var representationAssets = await db.FileRepresentations.AsNoTracking()
            .Where(x => x.ManagedObjectId == objectId).Select(x => x.FileVersion!.FileAssetId)
            .Distinct().ToArrayAsync(ct);
        var relatedAssets = versionAssets.Concat(representationAssets).Distinct().ToArray();
        var scopedAssets = await db.FileAssets.AsNoTracking()
            .Where(asset => relatedAssets.Contains(asset.Id) && asset.TenantId == tenantId && asset.OwnerUserId == ownerId &&
                (asset.ProjectId == null || ProjectContext.Matches(asset.ProjectId, content.ProjectId)) &&
                (!versionAssets.Contains(asset.Id) || (asset.State == FileAssetState.LogicalDeleted &&
                    asset.DeletedAt.HasValue && asset.DeletedAt <= now)))
            .CountAsync(ct);
        if (scopedAssets != relatedAssets.Length) return null;
        var retained = await db.FileRelations.AnyAsync(relation => relatedAssets.Contains(relation.FileAssetId) &&
            (relation.Kind == FileRelationKind.LegalHold || relation.Kind == FileRelationKind.SecurityHold ||
             relation.Kind == FileRelationKind.Discussion || relation.Kind == FileRelationKind.WorkItem), ct);
        return retained ? null : new PrimaryAuthority(content, pending);
    }

    private static bool IsDigest(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsValidTicket(FileDeletionRecord ticket, ManagedObjectState objectState)
        => ticket.State == FileDeletionState.PhysicalDeletePending
            ? !ticket.PrimaryDeletedAt.HasValue
            : objectState == ManagedObjectState.Tombstoned && ticket.PrimaryDeletedAt.HasValue &&
              ticket.State is (FileDeletionState.PrimaryDeleted or FileDeletionState.BackupRetentionPending or
                  FileDeletionState.FullyExpired or FileDeletionState.Verified);

    private static void SettleReceipts(IEnumerable<FileDeletionRecord> records, DateTimeOffset deletedAt, DateTimeOffset now)
    {
        foreach (var record in records)
        {
            record.State = FileDeletionState.PrimaryDeleted;
            record.PrimaryDeletedAt ??= deletedAt;
            record.UpdatedAt = now;
        }
    }

    private static void RequireOwnTransaction(IApplicationTransaction transaction)
    {
        if (!transaction.OwnsTransaction)
            throw new InvalidOperationException("Managed object reclamation requires an independent transaction.");
    }

    private sealed record PrimaryContent(Guid Id, Guid? TenantId, Guid? OwnerUserId, string ProjectId, string StorageId,
        ManagedObjectState State, int Generation, long Length, string? Digest, DateTimeOffset? TombstonedAt);
    private sealed record PrimaryAuthority(PrimaryContent Content, FileDeletionRecord[] Pending);
    private sealed record ClaimLease(Guid ClaimId, ManagedObjectReclaimKind Kind, int Generation, Guid AttemptId, DateTimeOffset ExpiresAt);
    private sealed record PrimaryAttempt(PrimaryContent Content, ClaimLease Lease, Guid[] TicketIds);
    private sealed record StagedContent(Guid Id, Guid? TenantId, Guid? OwnerUserId, string ProjectId, string StorageId,
        int Generation, DateTimeOffset StagedUntil);
    private sealed record StagedAttempt(StagedContent Content, ClaimLease Lease);
}
