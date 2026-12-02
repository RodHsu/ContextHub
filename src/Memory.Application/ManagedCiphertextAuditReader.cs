using System.Buffers;
using System.Security.Cryptography;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

internal enum ManagedCiphertextCheckOutcome
{
    Verified,
    Missing,
    ManifestInvalid,
    IntegrityFailure,
    StorageUnavailable,
    Changed
}

internal readonly record struct ManagedCiphertextCheck(ManagedCiphertextCheckOutcome Outcome, int ObservedBytes = 0);

internal sealed record ManagedCiphertextAuditObject(
    Guid Id,
    Guid? TenantId,
    Guid? OwnerUserId,
    string ProjectId,
    string StorageId,
    int Generation,
    long PlaintextLength,
    int ChunkSize,
    int ChunkCount);

internal sealed class ManagedCiphertextAuditReader(IApplicationDbContext dbContext, IManagedObjectStore objectStore)
{
    internal const int MaximumChunkSize = 16 * 1024 * 1024;

    public Task<Guid?> CaptureUpperObjectIdAsync(CancellationToken cancellationToken)
        => ReadyObjects().OrderByDescending(item => item.Id)
            .Select(item => (Guid?)item.Id).FirstOrDefaultAsync(cancellationToken);

    public Task<ManagedCiphertextAuditObject?> ReadNextAsync(Guid upperObjectId, Guid? afterObjectId, CancellationToken cancellationToken)
    {
        var candidates = ReadyObjects().Where(item => item.Id.CompareTo(upperObjectId) <= 0);
        if (afterObjectId is Guid after)
            candidates = candidates.Where(item => item.Id.CompareTo(after) > 0);
        return ProjectObjects(candidates.OrderBy(item => item.Id)).FirstOrDefaultAsync(cancellationToken);
    }

    public Task<ManagedCiphertextAuditObject?> ReadCurrentAsync(Guid objectId, CancellationToken cancellationToken)
        => ProjectObjects(ReadyObjects().Where(item => item.Id == objectId)).SingleOrDefaultAsync(cancellationToken);

    public async Task<ManagedCiphertextCheck> VerifyChunkAsync(
        ManagedCiphertextAuditObject candidate,
        int chunkIndex,
        CancellationToken cancellationToken)
    {
        if (await ReadCurrentAsync(candidate.Id, cancellationToken) != candidate)
            return new(ManagedCiphertextCheckOutcome.Changed);

        var chunk = await ReadChunkAsync(candidate.Id, chunkIndex, cancellationToken);
        var result = TryGetExpectedLength(candidate, chunkIndex, out var expectedLength) &&
            chunk is not null && IsValidChunk(chunk, chunkIndex, candidate.ChunkSize, expectedLength)
                ? await VerifyStoredBytesAsync(candidate.StorageId, chunkIndex, chunk, expectedLength, cancellationToken)
                : new ManagedCiphertextCheck(ManagedCiphertextCheckOutcome.ManifestInvalid);

        if (await ReadCurrentAsync(candidate.Id, cancellationToken) != candidate ||
            await ReadChunkAsync(candidate.Id, chunkIndex, cancellationToken) != chunk)
            return new(ManagedCiphertextCheckOutcome.Changed, result.ObservedBytes);

        return result;
    }

    internal static bool TryGetExpectedLength(ManagedCiphertextAuditObject candidate, int chunkIndex, out int length)
    {
        length = 0;
        if (candidate.Generation <= 0 ||
            candidate.ChunkSize is < 64 * 1024 or > MaximumChunkSize ||
            candidate.PlaintextLength <= 0 ||
            candidate.ChunkCount != ((candidate.PlaintextLength - 1) / candidate.ChunkSize) + 1 ||
            chunkIndex < 0 || chunkIndex >= candidate.ChunkCount ||
            !IsSha256(candidate.StorageId))
            return false;

        length = (int)Math.Min(candidate.ChunkSize, candidate.PlaintextLength - (long)chunkIndex * candidate.ChunkSize);
        return true;
    }

    private IQueryable<ManagedObject> ReadyObjects()
        => ManagedObjectLifecycle.Unclaimed(dbContext).AsNoTracking()
            .Where(item => item.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile && item.State == ManagedObjectState.Ready);

    private static IQueryable<ManagedCiphertextAuditObject> ProjectObjects(IQueryable<ManagedObject> objects)
        => objects.Select(item => new ManagedCiphertextAuditObject(item.Id, item.TenantId, item.OwnerUserId,
            item.ProjectId, item.StorageId, item.EncryptionGeneration, item.PlaintextLength, item.ChunkSize, item.ChunkCount));

    private Task<ChunkMetadata?> ReadChunkAsync(Guid objectId, int chunkIndex, CancellationToken cancellationToken)
        => dbContext.ManagedObjectChunks.AsNoTracking()
            .Where(chunk => chunk.ManagedObjectId == objectId && chunk.ChunkIndex == chunkIndex)
            .Select(chunk => new ChunkMetadata(chunk.Id, chunk.LocatorFormat, chunk.PlaintextOffset,
                chunk.PlaintextLength, chunk.CiphertextLength, chunk.CiphertextSha256))
            .SingleOrDefaultAsync(cancellationToken);

    private static bool IsValidChunk(ChunkMetadata chunk, int chunkIndex, int chunkSize, int expectedLength)
        => chunk.Offset == (long)chunkIndex * chunkSize &&
            chunk.PlaintextLength == expectedLength && chunk.CiphertextLength == expectedLength &&
            IsSha256(chunk.CiphertextSha256) &&
            (chunk.LocatorFormat == ManagedChunkLocatorFormat.LegacyIndex ||
                (chunk.LocatorFormat == ManagedChunkLocatorFormat.ImmutableAttempt && chunk.Id != Guid.Empty));

    private async Task<ManagedCiphertextCheck> VerifyStoredBytesAsync(
        string storageId,
        int chunkIndex,
        ChunkMetadata chunk,
        int expectedLength,
        CancellationToken cancellationToken)
    {
        var address = ManagedChunkAddress.ForChunk(storageId, chunkIndex, chunk.LocatorFormat, chunk.Id);
        var buffer = ArrayPool<byte>.Shared.Rent(expectedLength);
        try
        {
            var read = await objectStore.ReadChunkAsync(address, buffer.AsMemory(0, expectedLength), cancellationToken);
            if (read != expectedLength)
                return new(ManagedCiphertextCheckOutcome.IntegrityFailure, Math.Clamp(read, 0, expectedLength));

            var hash = Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, read)));
            var outcome = string.Equals(chunk.CiphertextSha256, hash, StringComparison.OrdinalIgnoreCase)
                ? ManagedCiphertextCheckOutcome.Verified
                : ManagedCiphertextCheckOutcome.IntegrityFailure;
            return new(outcome, read);
        }
        catch (FileNotFoundException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(ManagedCiphertextCheckOutcome.Missing);
        }
        catch (ManagedObjectContentIntegrityException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(ManagedCiphertextCheckOutcome.IntegrityFailure);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(ManagedCiphertextCheckOutcome.StorageUnavailable);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static bool IsSha256(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private sealed record ChunkMetadata(
        Guid Id, ManagedChunkLocatorFormat LocatorFormat, long Offset, int PlaintextLength, int CiphertextLength, string CiphertextSha256);
}
