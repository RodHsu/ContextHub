using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

internal static class ManagedObjectLifecycle
{
    internal static Task LockAsync(IApplicationDbContext db, Guid objectId, CancellationToken ct)
        => db.AcquireTransactionLockAsync(ObjectLockKey(objectId), ct);

    internal static Task LockSharedAsync(IApplicationDbContext db, Guid objectId, CancellationToken ct)
        => db.AcquireSharedTransactionLockAsync(ObjectLockKey(objectId), ct);

    private static string ObjectLockKey(Guid objectId) => $"managed-object-lifecycle:{objectId:D}";

    internal static async Task LockForAttachmentAsync(IApplicationDbContext db, Guid requestedId, Guid? selectedId, CancellationToken ct)
    {
        Guid[] ids = selectedId is Guid id && id != requestedId ? [requestedId, id] : [requestedId];
        Array.Sort(ids);
        foreach (var objectId in ids)
            await LockAsync(db, objectId, ct);
    }

    internal static IQueryable<ManagedObject> Unclaimed(IApplicationDbContext db)
        => db.ManagedObjects.AsNoTracking()
            .Where(item => !db.ManagedObjectReclaimClaims.Any(claim => claim.ManagedObjectId == item.Id));

    internal static Task<int> UpdateWrappedKeyAsync(
        IQueryable<ManagedObject> objects, ManagedObject current, WrappedManagedKey wrapped, DateTimeOffset now, CancellationToken ct) =>
        objects.Where(item => item.EncryptionGeneration == current.EncryptionGeneration && item.KeyId == current.KeyId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.KeyId, wrapped.KeyId)
                .SetProperty(item => item.WrappedDek, wrapped.Ciphertext)
                .SetProperty(item => item.WrapNonce, wrapped.Nonce)
                .SetProperty(item => item.WrapTag, wrapped.Tag)
                .SetProperty(item => item.UpdatedAt, now), ct);

    internal static async Task<bool> HasLiveReferenceAsync(IApplicationDbContext db, Guid objectId, CancellationToken ct)
        => await db.FileVersions.AnyAsync(version =>
               version.ManagedObjectId == objectId && version.Lifecycle != FileVersionLifecycle.LogicalDeleted, ct) ||
           await db.FileRepresentations.AnyAsync(representation =>
               representation.ManagedObjectId == objectId && representation.InvalidatedAt == null, ct);
}
