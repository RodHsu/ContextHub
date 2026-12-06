using System.Buffers;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Memory.Application;

public sealed class ManagedTransferOptions
{
    public const string SectionName = "ManagedTransfers";
    public int ChunkBytes { get; set; } = 4 * 1024 * 1024;
    public long MaxObjectBytes { get; set; } = 5L * 1024 * 1024 * 1024;
    public long MaxActiveUploadBytesPerOwnerProject { get; set; }
    public int MaxRangeBytes { get; set; } = 16 * 1024 * 1024;
    public int InlineMcpMaxBytes { get; set; } = 64 * 1024;
    public int SessionTtlMinutes { get; set; } = 15;
    public int StagedObjectTtlHours { get; set; } = 24;
    public int MaxConcurrency { get; set; } = 1;
    public long MaxBytesPerSecond { get; set; } = 32L * 1024 * 1024;
    public int ReconciliationIntervalMinutes { get; set; } = 30;
    public bool LegacyPhysicalReclamationEnabled { get; set; } = true;
    public bool DurablePhysicalReclamationEnabled { get; set; }
    public bool CiphertextAuditEnabled { get; set; }

    public int NormalizedChunkBytes => Math.Clamp(ChunkBytes, 64 * 1024, 16 * 1024 * 1024);
    public long NormalizedMaxObjectBytes => Math.Clamp(MaxObjectBytes, NormalizedChunkBytes, 5L * 1024 * 1024 * 1024 * 1024);
    public int NormalizedMaxRangeBytes => Math.Clamp(MaxRangeBytes, 64 * 1024, 64 * 1024 * 1024);
    public int NormalizedInlineMcpMaxBytes => Math.Clamp(InlineMcpMaxBytes, 0, 1024 * 1024);
    public TimeSpan NormalizedSessionTtl => TimeSpan.FromMinutes(Math.Clamp(SessionTtlMinutes, 1, 60));
    public TimeSpan NormalizedStagedObjectTtl => TimeSpan.FromHours(Math.Clamp(StagedObjectTtlHours, 1, 168));
    public int NormalizedMaxConcurrency => Math.Clamp(MaxConcurrency, 1, 8);
    public long NormalizedMaxBytesPerSecond => Math.Clamp(MaxBytesPerSecond, 64 * 1024, 1024L * 1024 * 1024);
}

public sealed record ManagedObjectRef(Guid ObjectId, int Generation);

public sealed record ManagedTransferSessionResult(
    Guid SessionId,
    Guid CapabilityId,
    string Capability,
    ManagedObjectRef Object,
    ManagedTransferOperation Operation,
    long Revision,
    int ChunkBytes,
    long MaxBytes,
    DateTimeOffset ExpiresAt,
    string ResourcePath)
{
    public long MaxBytesPerSecond { get; init; }
}

public sealed record CreateManagedUploadRequest(
    string ProjectId,
    long PlaintextLength,
    string Purpose,
    string IdempotencyKey,
    string? AgentId = null,
    Guid? ExecutionId = null);

public sealed record CreateManagedDownloadRequest(
    string ProjectId,
    Guid ObjectId,
    string Purpose,
    string IdempotencyKey,
    string? AgentId = null,
    Guid? ExecutionId = null,
    Guid? FileVersionId = null);

public sealed record ManagedChunkWriteRequest(
    Guid SessionId,
    string Capability,
    long ExpectedRevision,
    string RequestId,
    int ChunkIndex,
    byte[] Plaintext,
    string PlaintextSha256);

public sealed record ManagedTransferMutationResult(Guid SessionId, long Revision, long BytesTransferred, bool Replayed);

public sealed record ManagedUploadStatusRequest(
    Guid SessionId,
    string Capability,
    int? AfterChunkIndex = null,
    int Limit = 64,
    long? ExpectedRevision = null);

public sealed record ManagedUploadStatusResult(
    Guid SessionId,
    string State,
    long Revision,
    long UsedBytes,
    long TotalBytes,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<int> CommittedChunkIndexes,
    int? NextAfterChunkIndex,
    string? PlaintextSha256);

public sealed class ManagedUploadStatusRevisionChangedException : Exception
{
    public ManagedUploadStatusRevisionChangedException() : base("The upload revision changed. Request the first status page again.") { }
}

public sealed class ManagedUploadInitializationConsumedException : InvalidOperationException
{
    public ManagedUploadInitializationConsumedException() : base("The upload idempotency identity has already been consumed.") { }
}

public sealed class ManagedUploadQuotaExceededException()
    : InvalidOperationException("The active upload quota has been reached.");

public sealed class ManagedUploadAlreadyCompletedException()
    : InvalidOperationException("Managed upload is already complete.");

public sealed class ManagedRangeOutsideBoundaryException : InvalidOperationException
{
    internal const string BoundaryMessage = "Requested range is outside the authorized managed object boundary.";

    public ManagedRangeOutsideBoundaryException() : base(BoundaryMessage) { }
}

public sealed record ManagedRangeReadRequest(
    Guid SessionId,
    string Capability,
    long ExpectedRevision,
    string RequestId,
    long Offset,
    int Length);

public sealed record WrappedManagedKey(string KeyId, byte[] Ciphertext, byte[] Nonce, byte[] Tag);

public interface IManagedFileKeyAuthority
{
    WrappedManagedKey Wrap(Guid objectId, int generation, ReadOnlySpan<byte> plaintextKey);
    byte[] Unwrap(Guid objectId, int generation, WrappedManagedKey wrappedKey);
    WrappedManagedKey Rewrap(Guid objectId, int generation, WrappedManagedKey wrappedKey);
    void EnsureRotationKeys(string sourceKeyId, string targetKeyId) => throw new NotSupportedException("Managed file key rotation is unavailable.");
}

public readonly record struct ManagedChunkAddress(string StorageId, int ChunkIndex, Guid? AttemptId = null)
{
    internal static ManagedChunkAddress ForChunk(string storageId, ManagedObjectChunk chunk)
        => ForChunk(storageId, chunk.ChunkIndex, chunk.LocatorFormat, chunk.Id);

    internal static ManagedChunkAddress ForChunk(string storageId, int chunkIndex, ManagedChunkLocatorFormat format, Guid chunkId)
        => format switch
        {
            ManagedChunkLocatorFormat.LegacyIndex => new(storageId, chunkIndex),
            ManagedChunkLocatorFormat.ImmutableAttempt when chunkId != Guid.Empty => new(storageId, chunkIndex, chunkId),
            _ => throw new InvalidOperationException("Managed object chunk address is invalid.")
        };
}

public interface IManagedObjectStore
{
    Task PutChunkAsync(string storageId, int chunkIndex, ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken);
    Task<int> ReadChunkAsync(string storageId, int chunkIndex, Memory<byte> destination, CancellationToken cancellationToken);
    Task<bool> ChunkExistsAsync(string storageId, int chunkIndex, CancellationToken cancellationToken);
    Task DeleteObjectAsync(string storageId, CancellationToken cancellationToken);

    Task PutChunkAsync(ManagedChunkAddress address, ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken)
        => address.AttemptId is null ? PutChunkAsync(address.StorageId, address.ChunkIndex, ciphertext, cancellationToken)
            : throw new NotSupportedException("Immutable managed chunk addresses are required.");

    Task<int> ReadChunkAsync(ManagedChunkAddress address, Memory<byte> destination, CancellationToken cancellationToken)
        => address.AttemptId is null ? ReadChunkAsync(address.StorageId, address.ChunkIndex, destination, cancellationToken)
            : throw new NotSupportedException("Immutable managed chunk addresses are required.");

    Task<bool> ChunkExistsAsync(ManagedChunkAddress address, CancellationToken cancellationToken)
        => address.AttemptId is null ? ChunkExistsAsync(address.StorageId, address.ChunkIndex, cancellationToken)
            : throw new NotSupportedException("Immutable managed chunk addresses are required.");
}

public interface IManagedTransferService
{
    Task<ManagedTransferSessionResult> CreateUploadAsync(CreateManagedUploadRequest request, CancellationToken cancellationToken);
    Task<ManagedTransferSessionResult> CreateDownloadAsync(CreateManagedDownloadRequest request, CancellationToken cancellationToken);
    Task<ManagedUploadStatusResult> GetUploadStatusAsync(ManagedUploadStatusRequest request, CancellationToken cancellationToken);
    Task<ManagedTransferMutationResult> UploadChunkAsync(ManagedChunkWriteRequest request, CancellationToken cancellationToken);
    Task<ManagedTransferMutationResult> CompleteUploadAsync(Guid sessionId, string capability, long expectedRevision, string requestId, CancellationToken cancellationToken);
    Task CancelUploadAsync(Guid sessionId, string capability, CancellationToken cancellationToken);
    Task<long> CopyRangeAsync(ManagedRangeReadRequest request, Stream destination, CancellationToken cancellationToken);
    Task RevokeAsync(Guid sessionId, CancellationToken cancellationToken);
    Task RewrapObjectKeyAsync(Guid objectId, CancellationToken cancellationToken);
}

public sealed class ManagedTransferService(
    IApplicationDbContext dbContext,
    IRequestActorAccessor actorAccessor,
    IClock clock,
    IManagedObjectStore objectStore,
    IManagedFileKeyAuthority keyAuthority,
    IPlatformFoundationStore foundation,
    IOptions<ManagedTransferOptions> options) : IManagedTransferService
{
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int DekBytes = 32;
    private const int CompletionChunkPageSize = 64;
    private static readonly TimeSpan CompletionLockPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DownloadAdmissionTimeout = TimeSpan.FromSeconds(15);

    public async Task<ManagedTransferSessionResult> CreateUploadAsync(CreateManagedUploadRequest request, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var projectId = ProjectContext.Normalize(request.ProjectId);
        var actor = RequireActor(projectId, write: true);
        ValidatePurposeAndIdempotency(request.Purpose, request.IdempotencyKey);
        if (request.PlaintextLength <= 0 || request.PlaintextLength > settings.NormalizedMaxObjectBytes)
        {
            throw new InvalidOperationException("Managed object length is outside the configured transfer limit.");
        }

        var normalizedPurpose = request.Purpose.Trim();
        // Tenant-wide actors can see another owner's receipt. Serialize both actors
        // on the same key while keeping the existing lookup's visibility rules.
        var identity = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            actor.TenantId?.ToString("D"), ProjectContext.IdentityKey(projectId), normalizedPurpose, request.IdempotencyKey
        });
        var lockKey = "managed-upload-initialization:" + Convert.ToHexStringLower(SHA256.HashData(identity));
        return await dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await dbContext.AcquireTransactionLockAsync(lockKey, ct);
            var consumed = await Scope(dbContext.ManagedTransferSessions.AsNoTracking(), actor)
                .Where(x => x.Operation == ManagedTransferOperation.Upload && ProjectContext.Matches(x.ProjectId, projectId) && x.Purpose == normalizedPurpose)
                .Join(dbContext.ManagedTransferOperationRecords, session => session.Id, operation => operation.SessionId, (_, operation) => operation)
                .AnyAsync(operation => operation.RequestId == request.IdempotencyKey, ct);
            if (consumed) throw new ManagedUploadInitializationConsumedException();

            var quota = settings.MaxActiveUploadBytesPerOwnerProject;
            if (quota != 0)
            {
                await EnforceActiveUploadQuotaAsync(actor, projectId, request.PlaintextLength, quota, ct);
            }

            var now = clock.UtcNow;
            var objectId = Guid.NewGuid();
            var dek = RandomNumberGenerator.GetBytes(DekBytes);
            try
            {
                var wrapped = keyAuthority.Wrap(objectId, 1, dek);
                var managedObject = new ManagedObject
                {
                    Id = objectId,
                    TenantId = actor.TenantId,
                    OwnerUserId = actor.UserId,
                    ProjectId = projectId,
                    StorageId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
                    PlaintextLength = request.PlaintextLength,
                    ChunkSize = settings.NormalizedChunkBytes,
                    ChunkCount = checked((int)((request.PlaintextLength + settings.NormalizedChunkBytes - 1) / settings.NormalizedChunkBytes)),
                    KeyId = wrapped.KeyId,
                    WrappedDek = wrapped.Ciphertext,
                    WrapNonce = wrapped.Nonce,
                    WrapTag = wrapped.Tag,
                    StagedUntil = now + settings.NormalizedStagedObjectTtl,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                var (session, token) = CreateSession(managedObject, actor, request.Purpose, request.AgentId, request.ExecutionId, ManagedTransferOperation.Upload, request.PlaintextLength, now, settings);
                session.Operations.Add(new ManagedTransferOperationRecord
                {
                    RequestId = request.IdempotencyKey,
                    RequestHash = HashRequest("create-upload", projectId, request.PlaintextLength.ToString(), request.Purpose),
                    CreatedAt = now
                });
                await dbContext.ManagedObjects.AddAsync(managedObject, ct);
                await dbContext.ManagedTransferSessions.AddAsync(session, ct);
                await dbContext.SaveChangesAsync(ct);
                return Result(session, managedObject, token, settings.NormalizedChunkBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dek);
            }
        }, cancellationToken);
    }

    private async Task EnforceActiveUploadQuotaAsync(ContextHubRequestActor actor, string projectId, long length,
        long quota, CancellationToken ct)
    {
        if (quota < 0) throw new InvalidOperationException("The active upload quota configuration is invalid.");
        if (length > quota) throw new ManagedUploadQuotaExceededException();

        await dbContext.AcquireTransactionLockAsync(
            $"managed-active-upload-quota:{actor.TenantId:D}:{actor.UserId:D}:{ProjectContext.IdentityKey(projectId)}", ct);
        var now = clock.UtcNow;
        var reserved = await dbContext.ManagedTransferSessions.AsNoTracking()
            .Where(session => session.TenantId == actor.TenantId && session.OwnerUserId == actor.UserId &&
                ProjectContext.Matches(session.ProjectId, projectId) && session.Operation == ManagedTransferOperation.Upload &&
                session.State == ManagedTransferSessionState.Active && session.ExpiresAt > now)
            .SumAsync(session => (decimal)session.MaxBytes, ct);
        if (reserved > quota - length) throw new ManagedUploadQuotaExceededException();
    }

    public async Task<ManagedTransferSessionResult> CreateDownloadAsync(CreateManagedDownloadRequest request, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var projectId = ProjectContext.Normalize(request.ProjectId);
        var actor = RequireActor(projectId, write: false);
        ValidatePurposeAndIdempotency(request.Purpose, request.IdempotencyKey);
        using var deadline = new CancellationTokenSource(DownloadAdmissionTimeout);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            // Scope the object before taking a lock, then authorize the exact file and current claim state while holding it.
            await ManagedDownloadAuthorization.ReadAvailableObjectAsync(dbContext, actor, projectId, request.ObjectId, operation.Token);
            return await dbContext.ExecuteInTransactionAsync(async ct =>
            {
                await ManagedObjectLifecycle.LockSharedAsync(dbContext, request.ObjectId, ct);
                var managedObject = await ManagedDownloadAuthorization.AuthorizeAsync(dbContext, foundation, actor, projectId,
                    request.ObjectId, request.FileVersionId, request.Purpose, ct);
                var now = clock.UtcNow;
                var (session, token) = CreateSession(managedObject, actor, request.Purpose, request.AgentId, request.ExecutionId,
                    ManagedTransferOperation.Download, managedObject.PlaintextLength, now, settings, request.FileVersionId);
                session.Operations.Add(new ManagedTransferOperationRecord
                {
                    RequestId = request.IdempotencyKey,
                    RequestHash = HashRequest("create-download", projectId, request.ObjectId.ToString("D"), request.Purpose),
                    CreatedAt = now
                });
                await dbContext.ManagedTransferSessions.AddAsync(session, ct);
                await dbContext.SaveChangesAsync(ct);
                return Result(session, managedObject, token, managedObject.ChunkSize);
            }, operation.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Managed object is not available for transfer.");
        }
    }

    public Task<ManagedUploadStatusResult> GetUploadStatusAsync(ManagedUploadStatusRequest request, CancellationToken cancellationToken)
    {
        if (request.Limit is < 1 or > 128 || request.AfterChunkIndex is < 0 || request.ExpectedRevision is <= 0 ||
            (request.AfterChunkIndex.HasValue && !request.ExpectedRevision.HasValue))
        {
            throw new ArgumentException("Provide a limit from 1 to 128 and a nonnegative chunk cursor with its positive revision.");
        }

        return dbContext.ExecuteInTransactionAsync(async ct =>
        {
            var provisional = await LoadSessionAsync(request.SessionId, request.Capability, ManagedTransferOperation.Upload,
                null, ct, track: false, includeChunks: false);

            // Upload, revocation and expiry use this same session lock. Protect the object
            // while checking its state and reading the matching page of committed chunk rows.
            await dbContext.AcquireSharedTransactionLockAsync(SessionLockKey(request.SessionId), ct);
            await ManagedObjectLifecycle.LockSharedAsync(dbContext, provisional.ManagedObjectId, ct);
            var session = await LoadSessionAsync(request.SessionId, request.Capability, ManagedTransferOperation.Upload,
                null, ct, track: false, includeChunks: false);
            var managedObject = session.ManagedObject!;
            var completed = session.State == ManagedTransferSessionState.Completed;
            var requiredState = completed ? ManagedObjectState.Ready : ManagedObjectState.Staged;
            if (session.ManagedObjectId != provisional.ManagedObjectId ||
                !await ManagedObjectLifecycle.Unclaimed(dbContext).AnyAsync(item =>
                    item.Id == session.ManagedObjectId && item.TenantId == session.TenantId &&
                    item.OwnerUserId == session.OwnerUserId && ProjectContext.Matches(item.ProjectId, session.ProjectId) &&
                    item.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile && item.State == requiredState &&
                    item.EncryptionGeneration == session.EncryptionGeneration, ct))
            {
                throw new UnauthorizedAccessException("Upload status is unavailable.");
            }

            var checksum = completed ? managedObject.PlaintextSha256 : null;
            if (completed && (session.UsedBytes != managedObject.PlaintextLength ||
                              checksum is not { Length: 64 } || !checksum.All(Uri.IsHexDigit)))
            {
                throw new UnauthorizedAccessException("Upload status is unavailable.");
            }

            if (request.ExpectedRevision is { } expectedRevision && session.Revision != expectedRevision)
                throw new ManagedUploadStatusRevisionChangedException();

            var after = request.AfterChunkIndex ?? -1;
            var indexes = await dbContext.ManagedObjectChunks.AsNoTracking()
                .Where(chunk => chunk.ManagedObjectId == managedObject.Id && chunk.ChunkIndex > after)
                .OrderBy(chunk => chunk.ChunkIndex)
                .Select(chunk => chunk.ChunkIndex)
                .Take(request.Limit + 1)
                .ToArrayAsync(ct);
            var hasMore = indexes.Length > request.Limit;
            var page = hasMore ? indexes[..request.Limit] : indexes;
            return new ManagedUploadStatusResult(session.Id, session.State.ToString(), session.Revision, session.UsedBytes,
                managedObject.PlaintextLength, session.ExpiresAt, page, hasMore ? page[^1] : null, checksum?.ToLowerInvariant());
        }, cancellationToken);
    }

    public Task<ManagedTransferMutationResult> UploadChunkAsync(ManagedChunkWriteRequest request, CancellationToken cancellationToken)
        => ManagedTransferMetrics.MeasureAsync("upload_chunk", dbContext, () => UploadChunkCoreAsync(request, cancellationToken),
            result => result.Replayed ? ("replayed", 0) : ("succeeded", result.BytesTransferred));

    private async Task<ManagedTransferMutationResult> UploadChunkCoreAsync(ManagedChunkWriteRequest request, CancellationToken cancellationToken)
    {
        if (request.Plaintext is null) throw new InvalidOperationException("Chunk content is required.");
        try
        {
            return await dbContext.ExecuteInTransactionAsync(async transactionToken =>
            {
                await dbContext.AcquireTransactionLockAsync(SessionLockKey(request.SessionId), transactionToken);
                var session = await LoadSessionAsync(request.SessionId, request.Capability, ManagedTransferOperation.Upload, null,
                    transactionToken, onlyChunkIndex: request.ChunkIndex, track: false);
                var recorded = await FindUploadOperationAsync(session, request.RequestId, request.ExpectedRevision, transactionToken);
                var managedObject = session.ManagedObject!;
                if (request.ChunkIndex < 0 || request.ChunkIndex >= managedObject.ChunkCount)
                {
                    throw new InvalidOperationException("Chunk index is outside the managed object boundary.");
                }

                var expectedLength = request.ChunkIndex == managedObject.ChunkCount - 1
                    ? checked((int)(managedObject.PlaintextLength - ((long)request.ChunkIndex * managedObject.ChunkSize)))
                    : managedObject.ChunkSize;
                if (request.Plaintext.Length != expectedLength)
                {
                    throw new InvalidOperationException("Chunk length does not match the declared managed object layout.");
                }

                var suppliedHash = NormalizeSha256(request.PlaintextSha256);
                var actualHash = Convert.ToHexString(SHA256.HashData(request.Plaintext)).ToLowerInvariant();
                if (!FixedEquals(suppliedHash, actualHash)) throw new CryptographicException("Chunk integrity validation failed.");
                var requestHash = HashRequest("upload", session.Id.ToString("D"), request.ExpectedRevision.ToString(), request.ChunkIndex.ToString(), actualHash);
                if (recorded is not null) return ReplayUploadOperation(session, recorded, request.ExpectedRevision, requestHash);
                var writable = await LoadWritableUploadAsync(session, transactionToken);
                if (managedObject.Chunks.Any(x => x.ChunkIndex == request.ChunkIndex)) throw new InvalidOperationException("Chunk already exists; use the original request identity for an idempotent retry.");
                EnsureRateLimit(session, request.Plaintext.Length, managedObject.ChunkSize);

                var dek = Unwrap(managedObject);
                var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
                var ciphertext = new byte[request.Plaintext.Length];
                var tag = new byte[TagBytes];
                try
                {
                    var aad = BuildAad(managedObject, request.ChunkIndex, request.Plaintext.Length);
                    using var aes = new AesGcm(dek, TagBytes);
                    aes.Encrypt(nonce, request.Plaintext, ciphertext, tag, aad);
                    var chunk = new ManagedObjectChunk
                    {
                        ManagedObjectId = managedObject.Id,
                        ChunkIndex = request.ChunkIndex,
                        LocatorFormat = ManagedChunkLocatorFormat.ImmutableAttempt,
                        PlaintextOffset = (long)request.ChunkIndex * managedObject.ChunkSize,
                        PlaintextLength = request.Plaintext.Length,
                        CiphertextLength = ciphertext.Length,
                        Nonce = nonce,
                        AuthenticationTag = tag,
                        PlaintextSha256 = actualHash,
                        CiphertextSha256 = Convert.ToHexString(SHA256.HashData(ciphertext)).ToLowerInvariant(),
                        CreatedAt = clock.UtcNow
                    };
                    // A retry after rollback writes a fresh immutable attempt. Only committed
                    // chunk metadata selects an address, so an uncertain commit cannot lose bytes.
                    await objectStore.PutChunkAsync(ManagedChunkAddress.ForChunk(managedObject.StorageId, chunk), ciphertext, transactionToken);
                    await dbContext.ManagedObjectChunks.AddAsync(chunk, transactionToken);
                    writable.UsedBytes = checked(session.UsedBytes + request.Plaintext.Length);
                    writable.Revision++;
                    writable.UpdatedAt = clock.UtcNow;
                    var operation = NewOperation(request.RequestId, requestHash, request.Plaintext.Length);
                    operation.SessionId = session.Id;
                    await dbContext.ManagedTransferOperationRecords.AddAsync(operation, transactionToken);
                    try
                    {
                        await dbContext.SaveChangesAsync(transactionToken);
                    }
                    catch (DbUpdateConcurrencyException exception)
                    {
                        throw new InvalidOperationException($"Managed transfer persistence conflict: {string.Join(',', exception.Entries.Select(x => $"{x.Metadata.ClrType.Name}:{x.State}"))}.", exception);
                    }
                    return new ManagedTransferMutationResult(session.Id, writable.Revision, request.Plaintext.Length, false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(dek);
                    CryptographicOperations.ZeroMemory(ciphertext);
                }
            }, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(request.Plaintext);
        }
    }

    public async Task<ManagedTransferMutationResult> CompleteUploadAsync(
        Guid sessionId, string capability, long expectedRevision, string requestId, CancellationToken cancellationToken)
    {
        var lockKey = SessionLockKey(sessionId);
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            var result = await TryCompleteUploadAsync(lockKey, sessionId, capability, expectedRevision, requestId, cancellationToken);
            if (result is not null) return result;

            // Another caller may still be hashing a large object. Wait outside the transaction
            // so the retry does not hold a connection or run into the SQL command timeout.
            var remaining = options.Value.NormalizedSessionTtl - TimeProvider.System.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("Managed upload completion lock timed out.");

            await Task.Delay(remaining < CompletionLockPollInterval ? remaining : CompletionLockPollInterval, cancellationToken);
        }
    }

    private async Task<ManagedTransferMutationResult?> TryCompleteUploadAsync(
        string lockKey, Guid sessionId, string capability, long expectedRevision, string requestId, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!transaction.OwnsTransaction)
        {
            await dbContext.AcquireTransactionLockAsync(lockKey, cancellationToken);
            return await CompleteLockedUploadAsync(sessionId, capability, expectedRevision, requestId, cancellationToken);
        }

        var result = await dbContext.TryAcquireTransactionLockAsync(lockKey, cancellationToken)
            ? await CompleteLockedUploadAsync(sessionId, capability, expectedRevision, requestId, cancellationToken)
            : null;
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<ManagedTransferMutationResult> CompleteLockedUploadAsync(
        Guid sessionId, string capability, long expectedRevision, string requestId, CancellationToken cancellationToken)
    {
        var session = await LoadSessionAsync(sessionId, capability, ManagedTransferOperation.Upload, null,
            cancellationToken, includeChunks: false, track: false);
        var recorded = await FindUploadOperationAsync(session, requestId, expectedRevision, cancellationToken);
        var requestHash = HashRequest("complete", session.Id.ToString("D"), expectedRevision.ToString());
        if (recorded is not null) return ReplayUploadOperation(session, recorded, expectedRevision, requestHash);
        var writable = await LoadWritableUploadAsync(session, cancellationToken);
        var managedObject = session.ManagedObject!;
        if (session.UsedBytes != managedObject.PlaintextLength ||
            await dbContext.ManagedObjectChunks.CountAsync(chunk => chunk.ManagedObjectId == managedObject.Id, cancellationToken) != managedObject.ChunkCount)
        {
            throw new InvalidOperationException("Managed upload is incomplete.");
        }

        writable.ManagedObject!.PlaintextSha256 = await ComputePlaintextHashAsync(managedObject, cancellationToken);
        writable.ManagedObject.State = ManagedObjectState.Ready;
        writable.ManagedObject.UpdatedAt = clock.UtcNow;
        writable.State = ManagedTransferSessionState.Completed;
        writable.Revision++;
        writable.UpdatedAt = clock.UtcNow;
        var operation = NewOperation(requestId, requestHash, 0);
        operation.SessionId = session.Id;
        await dbContext.ManagedTransferOperationRecords.AddAsync(operation, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new ManagedTransferMutationResult(session.Id, writable.Revision, 0, false);
    }

    private async Task<ManagedTransferSession> LoadWritableUploadAsync(ManagedTransferSession snapshot, CancellationToken ct)
    {
        await ManagedObjectLifecycle.LockAsync(dbContext, snapshot.ManagedObjectId, ct);
        var writableObjects = ManagedObjectLifecycle.Unclaimed(dbContext).Where(item =>
            item.Id == snapshot.ManagedObjectId && item.TenantId == snapshot.TenantId &&
            item.OwnerUserId == snapshot.OwnerUserId && ProjectContext.Matches(item.ProjectId, snapshot.ProjectId) &&
            item.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile && item.State == ManagedObjectState.Staged &&
            item.EncryptionGeneration == snapshot.EncryptionGeneration);
        var now = clock.UtcNow;
        var current = await dbContext.ManagedTransferSessions.AsNoTracking().AnyAsync(session =>
            session.Id == snapshot.Id && session.Revision == snapshot.Revision &&
            session.State == ManagedTransferSessionState.Active && session.ExpiresAt > now &&
            writableObjects.Any(item => item.Id == session.ManagedObjectId), ct);
        if (!current) throw new UnauthorizedAccessException("Transfer capability is not active.");

        var tracked = await dbContext.ManagedTransferSessions.Include(x => x.ManagedObject)
            .SingleAsync(session => session.Id == snapshot.Id, ct);
        if (tracked.Revision != snapshot.Revision || tracked.State != ManagedTransferSessionState.Active ||
            tracked.ManagedObject?.State != ManagedObjectState.Staged ||
            tracked.ManagedObject.EncryptionGeneration != snapshot.EncryptionGeneration)
            throw new UnauthorizedAccessException("Transfer capability is not active.");
        return tracked;
    }

    public Task<long> CopyRangeAsync(ManagedRangeReadRequest request, Stream destination, CancellationToken cancellationToken)
        => ManagedTransferMetrics.MeasureAsync("download_range", dbContext, () => CopyRangeCoreAsync(request, destination, cancellationToken),
            copied => copied == request.Length ? ("succeeded", copied) : ("failed", 0));

    private Task<long> CopyRangeCoreAsync(ManagedRangeReadRequest request, Stream destination, CancellationToken cancellationToken)
        => dbContext.ExecuteInTransactionAsync(async transactionToken =>
        {
            await dbContext.AcquireTransactionLockAsync(SessionLockKey(request.SessionId), transactionToken);
            var provisional = await LoadSessionAsync(request.SessionId, request.Capability, ManagedTransferOperation.Download,
                request.ExpectedRevision, transactionToken, track: false, includeChunks: false);
            await ManagedObjectLifecycle.LockSharedAsync(dbContext, provisional.ManagedObjectId, transactionToken);

            var session = await LoadSessionAsync(request.SessionId, request.Capability, ManagedTransferOperation.Download,
                request.ExpectedRevision, transactionToken, track: false, includeChunks: false);
            if (session.ManagedObjectId != provisional.ManagedObjectId || session.FileVersionId != provisional.FileVersionId ||
                session.EncryptionGeneration != provisional.EncryptionGeneration)
                throw new UnauthorizedAccessException("Transfer capability revision is stale.");
            var current = await ManagedDownloadAuthorization.AuthorizeAsync(dbContext, foundation, actorAccessor.Current,
                session.ProjectId, session.ManagedObjectId, session.FileVersionId, session.Purpose, transactionToken);
            if (current.EncryptionGeneration != session.EncryptionGeneration)
                throw new UnauthorizedAccessException("Transfer capability revision is stale.");
            var managedObject = session.ManagedObject!;
            if (managedObject.PlaintextLength < 0)
                throw new InvalidOperationException(ManagedRangeOutsideBoundaryException.BoundaryMessage);
            if (request.Offset < 0 || request.Length <= 0 || request.Length > options.Value.NormalizedMaxRangeBytes ||
                request.Offset > managedObject.PlaintextLength || request.Length > managedObject.PlaintextLength - request.Offset)
            {
                throw new ManagedRangeOutsideBoundaryException();
            }
            ValidateRequestId(request.RequestId);
            var requestId = request.RequestId.Trim();
            if (session.UsedBytes + request.Length > session.MaxBytes) throw new InvalidOperationException("Transfer capability byte limit exceeded.");
            EnsureRateLimit(session, request.Length, Math.Max(managedObject.ChunkSize, options.Value.NormalizedMaxRangeBytes));
            var requestHash = HashRequest("download", session.Id.ToString("D"), session.Revision.ToString(), request.Offset.ToString(), request.Length.ToString());
            if (await dbContext.ManagedTransferOperationRecords.AnyAsync(x => x.SessionId == session.Id && x.RequestId == requestId, transactionToken))
            {
                throw new InvalidOperationException("Download request identity has already been consumed.");
            }

            // Under a shared object lock only the transfer accounting row is writable.
            var writable = await dbContext.ManagedTransferSessions.SingleOrDefaultAsync(x => x.Id == session.Id &&
                x.State == ManagedTransferSessionState.Active && x.Revision == session.Revision, transactionToken);
            if (writable is null || writable.State != ManagedTransferSessionState.Active || session.ExpiresAt <= clock.UtcNow)
                throw new UnauthorizedAccessException("Transfer capability is not active.");
            if (writable.Revision != session.Revision || writable.UsedBytes != session.UsedBytes ||
                writable.ManagedObjectId != session.ManagedObjectId || writable.FileVersionId != session.FileVersionId ||
                writable.EncryptionGeneration != session.EncryptionGeneration)
                throw new UnauthorizedAccessException("Transfer capability revision is stale.");

            var end = request.Offset + request.Length;
            var firstChunk = checked((int)(request.Offset / managedObject.ChunkSize));
            var lastChunk = checked((int)((end - 1) / managedObject.ChunkSize));
            if (lastChunk >= managedObject.ChunkCount)
                throw new ManagedObjectContentIntegrityException();

            var chunks = await dbContext.ManagedObjectChunks.AsNoTracking()
                .Where(chunk => chunk.ManagedObjectId == managedObject.Id && chunk.ChunkIndex >= firstChunk && chunk.ChunkIndex <= lastChunk)
                .ToDictionaryAsync(chunk => chunk.ChunkIndex, transactionToken);
            for (var index = firstChunk; index <= lastChunk; index++)
            {
                if (!chunks.TryGetValue(index, out var chunk))
                    throw new CryptographicException("Managed object chunk metadata is incomplete.");
                ValidateStoredChunkLayout(managedObject, chunk);
            }

            // Existing streams continue under the request's cancellation token once admitted.
            var dek = Unwrap(managedObject);
            var buffer = ArrayPool<byte>.Shared.Rent(managedObject.ChunkSize);
            var plaintext = ArrayPool<byte>.Shared.Rent(managedObject.ChunkSize);
            long copied = 0;
            try
            {
                for (var index = firstChunk; index <= lastChunk; index++)
                {
                    var chunk = chunks[index];
                    var read = await ReadStoredChunkAsync(ManagedChunkAddress.ForChunk(managedObject.StorageId, chunk),
                        buffer.AsMemory(0, chunk.CiphertextLength), transactionToken);
                    if (read != chunk.CiphertextLength || !FixedEquals(chunk.CiphertextSha256, Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, read))).ToLowerInvariant()))
                        throw new ManagedObjectContentIntegrityException();
                    DecryptStoredChunk(managedObject, chunk, dek, buffer.AsSpan(0, read), plaintext.AsSpan(0, chunk.PlaintextLength));
                    var chunkStart = chunk.PlaintextOffset;
                    var copyStart = Math.Max(request.Offset, chunkStart);
                    var copyEnd = Math.Min(end, chunkStart + chunk.PlaintextLength);
                    var sourceOffset = checked((int)(copyStart - chunkStart));
                    var count = checked((int)(copyEnd - copyStart));
                    await destination.WriteAsync(plaintext.AsMemory(sourceOffset, count), transactionToken);
                    copied += count;
                    CryptographicOperations.ZeroMemory(plaintext.AsSpan(0, chunk.PlaintextLength));
                }
                if (copied != request.Length)
                    throw new ManagedObjectContentIntegrityException();

                writable.UsedBytes = checked(session.UsedBytes + copied);
                writable.Revision++;
                writable.UpdatedAt = clock.UtcNow;
                var operation = NewOperation(request.RequestId, requestHash, copied);
                operation.SessionId = session.Id;
                await dbContext.ManagedTransferOperationRecords.AddAsync(operation, transactionToken);
                await dbContext.SaveChangesAsync(transactionToken);
                return copied;
            }
            catch (FileNotFoundException exception) when (exception is not ManagedObjectContentMissingException)
            {
                throw new InvalidOperationException("Managed object content is unavailable.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dek);
                CryptographicOperations.ZeroMemory(buffer);
                CryptographicOperations.ZeroMemory(plaintext);
                ArrayPool<byte>.Shared.Return(buffer);
                ArrayPool<byte>.Shared.Return(plaintext);
            }
        }, cancellationToken);

    private async Task<int> ReadStoredChunkAsync(ManagedChunkAddress address, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            return await objectStore.ReadChunkAsync(address, buffer, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ManagedObjectContentMissingException();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ManagedObjectReadUnavailableException();
        }
    }

    public Task RevokeAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        return dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await dbContext.AcquireTransactionLockAsync(SessionLockKey(sessionId), ct);
            var sessions = Scope(dbContext.ManagedTransferSessions.AsNoTracking(), actor).Where(x => x.Id == sessionId);
            var session = await sessions.Select(x => new { x.ProjectId, x.Revision }).SingleOrDefaultAsync(ct)
                ?? throw new KeyNotFoundException("Transfer session was not found.");
            ActorAuthorization.EnsureProjectAllowed(actor, session.ProjectId, write: true);
            var now = clock.UtcNow;
            var affected = await sessions.Where(x => x.Revision == session.Revision).ExecuteUpdateAsync(update => update
                .SetProperty(x => x.State, ManagedTransferSessionState.Revoked)
                .SetProperty(x => x.Revision, x => x.Revision + 1)
                .SetProperty(x => x.UpdatedAt, now), ct);
            if (affected != 1) throw new InvalidOperationException("Transfer session changed during revocation.");
            return true;
        }, cancellationToken);
    }

    public Task CancelUploadAsync(Guid sessionId, string capability, CancellationToken cancellationToken)
        => dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await dbContext.AcquireTransactionLockAsync(SessionLockKey(sessionId), ct);
            var session = await LoadSessionAsync(sessionId, capability, ManagedTransferOperation.Upload, null,
                ct, track: false, includeChunks: false, forUploadCancellation: true);
            if (session.State == ManagedTransferSessionState.Revoked) return true;
            if (session.State == ManagedTransferSessionState.Completed) throw new ManagedUploadAlreadyCompletedException();

            var writable = await LoadWritableUploadAsync(session, ct);
            writable.State = ManagedTransferSessionState.Revoked;
            writable.Revision++;
            writable.UpdatedAt = clock.UtcNow;
            await dbContext.SaveChangesAsync(ct);
            return true;
        }, cancellationToken);

    public Task RewrapObjectKeyAsync(Guid objectId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.SecurityManage);
        return dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await ManagedObjectLifecycle.LockAsync(dbContext, objectId, ct);
            var objects = Scope(ManagedObjectLifecycle.Unclaimed(dbContext), actor).Where(x => x.Id == objectId);
            var managedObject = await objects.SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException("Managed object was not found.");
            var rewrapped = keyAuthority.Rewrap(managedObject.Id, managedObject.EncryptionGeneration, Wrapped(managedObject));
            var now = clock.UtcNow;
            var affected = await ManagedObjectLifecycle.UpdateWrappedKeyAsync(objects, managedObject, rewrapped, now, ct);
            if (affected != 1) throw new KeyNotFoundException("Managed object was not found.");
            return true;
        }, cancellationToken);
    }

    internal static string SessionLockKey(Guid sessionId) => $"managed-transfer:{sessionId:D}";

    private ContextHubRequestActor RequireActor(string projectId, bool write)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, write ? SecurityScopes.MemoryWrite : SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureProjectAllowed(actor, projectId, write);
        return actor;
    }

    private async Task<ManagedTransferSession> LoadSessionAsync(Guid id, string capability, ManagedTransferOperation operation,
        long? expectedRevision, CancellationToken cancellationToken, int? onlyChunkIndex = null, bool track = true, bool includeChunks = true,
        bool forUploadCancellation = false)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, operation == ManagedTransferOperation.Upload ? SecurityScopes.MemoryWrite : SecurityScopes.MemoryRead);
        var sessions = track ? dbContext.ManagedTransferSessions : dbContext.ManagedTransferSessions.AsNoTracking();
        // Redeem download capabilities as the issuing user, even for tenant administrators.
        var ownerScoped = forUploadCancellation || operation == ManagedTransferOperation.Download
            ? sessions.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : Scope(sessions, actor);
        var scoped = ownerScoped.Include(x => x.ManagedObject);
        var query = includeChunks
            ? scoped.ThenInclude(x => x!.Chunks.Where(chunk => onlyChunkIndex == null || chunk.ChunkIndex == onlyChunkIndex))
            : (IQueryable<ManagedTransferSession>)scoped;
        var session = await query
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new UnauthorizedAccessException("Transfer capability is invalid.");
        ActorAuthorization.EnsureProjectAllowed(actor, session.ProjectId, operation == ManagedTransferOperation.Upload);
        var mayReplayUpload = operation == ManagedTransferOperation.Upload && !expectedRevision.HasValue;
        var replayable = mayReplayUpload && (session.State == ManagedTransferSessionState.Completed ||
            (forUploadCancellation && session.State == ManagedTransferSessionState.Revoked));
        if (session.Operation != operation || session.ExpiresAt <= clock.UtcNow ||
            (session.State != ManagedTransferSessionState.Active && !replayable))
        {
            throw new UnauthorizedAccessException("Transfer capability is not active.");
        }
        if ((expectedRevision.HasValue && session.Revision != expectedRevision.Value) ||
            session.EncryptionGeneration != session.ManagedObject!.EncryptionGeneration)
        {
            throw new UnauthorizedAccessException("Transfer capability revision is stale.");
        }
        var tokenHash = HashCapability(capability, session.FileVersionId);
        if (!FixedEquals(session.CapabilityHash, tokenHash)) throw new UnauthorizedAccessException("Transfer capability is invalid.");
        return session;
    }

    private static (ManagedTransferSession Session, string Token) CreateSession(
        ManagedObject managedObject,
        ContextHubRequestActor actor,
        string purpose,
        string? agentId,
        Guid? executionId,
        ManagedTransferOperation operation,
        long maxBytes,
        DateTimeOffset now,
        ManagedTransferOptions settings,
        Guid? fileVersionId = null)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return (new ManagedTransferSession
        {
            ManagedObjectId = managedObject.Id,
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = managedObject.ProjectId,
            ActorId = actor.UserId?.ToString("D") ?? throw new UnauthorizedAccessException("A tenant actor is required."),
            AgentId = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim(),
            ExecutionId = executionId,
            CapabilityHash = HashCapability(token, fileVersionId),
            FileVersionId = fileVersionId,
            Operation = operation,
            Purpose = purpose.Trim(),
            MaxBytes = maxBytes,
            MaxConcurrency = settings.NormalizedMaxConcurrency,
            MaxBytesPerSecond = settings.NormalizedMaxBytesPerSecond,
            EncryptionGeneration = managedObject.EncryptionGeneration,
            ExpiresAt = now + settings.NormalizedSessionTtl,
            CreatedAt = now,
            UpdatedAt = now
        }, token);
    }

    private static ManagedTransferSessionResult Result(ManagedTransferSession session, ManagedObject managedObject, string token, int chunkBytes)
        => new(session.Id, session.CapabilityId, token, new ManagedObjectRef(managedObject.Id, managedObject.EncryptionGeneration), session.Operation, session.Revision, chunkBytes, session.MaxBytes, session.ExpiresAt, $"/api/transfers/{session.Id:D}")
        {
            MaxBytesPerSecond = session.MaxBytesPerSecond
        };

    private async Task<ManagedTransferOperationRecord?> FindUploadOperationAsync(
        ManagedTransferSession session, string requestId, long expectedRevision, CancellationToken cancellationToken)
    {
        ValidateRequestId(requestId);
        var normalizedRequestId = requestId.Trim();
        var existing = await dbContext.ManagedTransferOperationRecords.AsNoTracking().SingleOrDefaultAsync(x => x.SessionId == session.Id && x.RequestId == normalizedRequestId, cancellationToken);
        if (existing is null)
        {
            if (session.State != ManagedTransferSessionState.Active)
                throw new UnauthorizedAccessException("Transfer capability is not active.");
            if (session.Revision != expectedRevision)
                throw new UnauthorizedAccessException("Transfer capability revision is stale.");
        }
        return existing;
    }

    private static ManagedTransferMutationResult ReplayUploadOperation(
        ManagedTransferSession session, ManagedTransferOperationRecord recorded, long expectedRevision, string requestHash)
    {
        if (!FixedEquals(recorded.RequestHash, requestHash))
            throw new UnauthorizedAccessException("Transfer request identity replay does not match the original operation.");

        // Each committed upload operation increments its original request revision exactly once.
        return new ManagedTransferMutationResult(session.Id, checked(expectedRevision + 1), recorded.BytesTransferred, true);
    }

    private ManagedTransferOperationRecord NewOperation(string requestId, string requestHash, long bytes)
    {
        ValidateRequestId(requestId);
        return new ManagedTransferOperationRecord { RequestId = requestId.Trim(), RequestHash = requestHash, BytesTransferred = bytes, CreatedAt = clock.UtcNow };
    }

    private byte[] Unwrap(ManagedObject managedObject)
        => keyAuthority.Unwrap(managedObject.Id, managedObject.EncryptionGeneration, Wrapped(managedObject));

    private async Task<string> ComputePlaintextHashAsync(ManagedObject managedObject, CancellationToken cancellationToken)
    {
        var dek = Unwrap(managedObject);
        var ciphertext = ArrayPool<byte>.Shared.Rent(managedObject.ChunkSize);
        var plaintext = ArrayPool<byte>.Shared.Rent(managedObject.ChunkSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            var nextIndex = 0;
            while (nextIndex < managedObject.ChunkCount)
            {
                var page = await dbContext.ManagedObjectChunks.AsNoTracking()
                    .Where(chunk => chunk.ManagedObjectId == managedObject.Id && chunk.ChunkIndex >= nextIndex)
                    .OrderBy(chunk => chunk.ChunkIndex)
                    .Take(CompletionChunkPageSize)
                    .ToArrayAsync(cancellationToken);
                if (page.Length == 0) throw new InvalidOperationException("Managed upload is incomplete.");

                foreach (var chunk in page)
                {
                    if (chunk.ChunkIndex != nextIndex || nextIndex >= managedObject.ChunkCount)
                        throw new InvalidOperationException("Managed upload is incomplete.");

                    ValidateStoredChunkLayout(managedObject, chunk);

                    var read = await ReadStoredChunkAsync(ManagedChunkAddress.ForChunk(managedObject.StorageId, chunk),
                        ciphertext.AsMemory(0, chunk.CiphertextLength), cancellationToken);
                    if (read != chunk.CiphertextLength || !FixedEquals(chunk.CiphertextSha256, Convert.ToHexString(SHA256.HashData(ciphertext.AsSpan(0, read))).ToLowerInvariant()))
                        throw new ManagedObjectContentIntegrityException();

                    DecryptStoredChunk(managedObject, chunk, dek, ciphertext.AsSpan(0, read), plaintext.AsSpan(0, chunk.PlaintextLength));
                    hash.AppendData(plaintext.AsSpan(0, chunk.PlaintextLength));
                    CryptographicOperations.ZeroMemory(plaintext.AsSpan(0, chunk.PlaintextLength));
                    nextIndex++;
                }
            }
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(plaintext);
            ArrayPool<byte>.Shared.Return(ciphertext);
            ArrayPool<byte>.Shared.Return(plaintext);
        }
    }

    private static void ValidateStoredChunkLayout(ManagedObject managedObject, ManagedObjectChunk chunk)
    {
        var offset = (long)chunk.ChunkIndex * managedObject.ChunkSize;
        var length = Math.Min(managedObject.ChunkSize, managedObject.PlaintextLength - offset);
        if (length <= 0 || chunk.PlaintextOffset != offset ||
            chunk.PlaintextLength != length || chunk.CiphertextLength != length)
            throw new ManagedObjectContentIntegrityException();
    }

    private static void DecryptStoredChunk(
        ManagedObject managedObject, ManagedObjectChunk chunk, ReadOnlySpan<byte> dek, ReadOnlySpan<byte> ciphertext, Span<byte> plaintext)
    {
        using var aes = new AesGcm(dek, TagBytes);
        try
        {
            aes.Decrypt(chunk.Nonce, ciphertext, chunk.AuthenticationTag, plaintext,
                BuildAad(managedObject, chunk.ChunkIndex, chunk.PlaintextLength));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new ManagedObjectContentIntegrityException();
        }
    }

    private static WrappedManagedKey Wrapped(ManagedObject managedObject)
        => new(managedObject.KeyId, managedObject.WrappedDek, managedObject.WrapNonce, managedObject.WrapTag);

    private static byte[] BuildAad(ManagedObject value, int chunkIndex, int plaintextLength)
        => Encoding.UTF8.GetBytes(string.Join('|', "ContextHub.ManagedFile", value.EncryptionSchemaVersion, value.TenantId, value.ProjectId, value.Id, value.EncryptionGeneration, chunkIndex, plaintextLength));

    private static string HashCapability(string capability, Guid? fileVersionId)
    {
        if (string.IsNullOrWhiteSpace(capability)) throw new UnauthorizedAccessException("Transfer capability is required.");
        if (fileVersionId is not { } version)
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(capability))).ToLowerInvariant();

        var scopedHash = HashRequest("ContextHub.ManagedFile.PinnedDownloadCapability.v1", version.ToString("D"), capability);
        Span<byte> frame = stackalloc byte[1 + scopedHash.Length];
        // The old verifier hashes UTF-8 text. Keep the pinned verifier's binary input
        // domain disjoint without changing the persisted lowercase hex representation.
        frame[0] = 0xff;
        Encoding.ASCII.GetBytes(scopedHash.AsSpan(), frame[1..]);
        return Convert.ToHexString(SHA256.HashData(frame)).ToLowerInvariant();
    }

    private static string HashRequest(params string[] values)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', values)))).ToLowerInvariant();

    private static bool FixedEquals(string left, string right)
    {
        var a = Encoding.ASCII.GetBytes(left);
        var b = Encoding.ASCII.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string NormalizeSha256(string value)
    {
        var normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Length != 64 || normalized.Any(ch => !Uri.IsHexDigit(ch))) throw new InvalidOperationException("A lowercase or uppercase SHA-256 checksum is required.");
        return normalized;
    }

    private static void ValidatePurposeAndIdempotency(string purpose, string idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(purpose) || purpose.Trim().Length > 200) throw new InvalidOperationException("Transfer purpose is required and must not exceed 200 characters.");
        ValidateRequestId(idempotencyKey);
    }

    private void EnsureRateLimit(ManagedTransferSession session, long additionalBytes, int burstBytes)
    {
        var elapsedSeconds = Math.Max(1d, (clock.UtcNow - session.CreatedAt).TotalSeconds);
        var sustainedAllowance = checked((long)Math.Ceiling(elapsedSeconds * session.MaxBytesPerSecond));
        var allowance = Math.Min(session.MaxBytes, Math.Max(burstBytes, sustainedAllowance));
        if (session.UsedBytes + additionalBytes > allowance)
        {
            throw new InvalidOperationException("Transfer capability rate limit exceeded.");
        }
    }

    private static void ValidateRequestId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > 200) throw new InvalidOperationException("Transfer request identity is required and must not exceed 200 characters.");
    }

    private static IQueryable<T> Scope<T>(IQueryable<T> query, ContextHubRequestActor actor) where T : class
        => !actor.HasUser ? query : actor.IsServiceActor || actor.IsAdmin
            ? query.Where(x => EF.Property<Guid?>(x, "TenantId") == actor.TenantId)
            : query.Where(x => EF.Property<Guid?>(x, "TenantId") == actor.TenantId && EF.Property<Guid?>(x, "OwnerUserId") == actor.UserId);
}

public interface IManagedObjectReconciliationService
{
    Task<ManagedObjectReconciliationResult> RunAsync(CancellationToken cancellationToken);
}

public sealed record ManagedObjectReconciliationResult(int Orphaned, int Missing, int Checked);

public sealed class ManagedObjectReconciliationService(
    IApplicationDbContext dbContext,
    IManagedObjectStore objectStore,
    IClock clock,
    IOptions<ManagedTransferOptions> options) : IManagedObjectReconciliationService
{
    internal const int ExpiryPageSize = 128;
    internal const int PresenceObjectPageSize = 32;
    internal const int PresenceChunkPageSize = 128;

    public async Task<ManagedObjectReconciliationResult> RunAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var legacyReclamationEnabled = options.Value.LegacyPhysicalReclamationEnabled;
        // Provider failures must not postpone transfer expiry in the database.
        await ExpireDueSessionsAsync(now, legacyReclamationEnabled, cancellationToken);

        return legacyReclamationEnabled
            ? await RunLegacyReconciliationAsync(now, cancellationToken)
            : await ScanReadyObjectsAsync(now, cancellationToken);
    }

    private async Task<ManagedObjectReconciliationResult> RunLegacyReconciliationAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var candidates = await dbContext.ManagedObjects.Include(x => x.Chunks)
            .Where(x => x.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile &&
                (x.State == ManagedObjectState.Ready ||
                    (x.State == ManagedObjectState.Staged && x.StagedUntil <= now)))
            .ToArrayAsync(cancellationToken);
        var orphaned = 0;
        var missing = 0;
        foreach (var item in candidates)
        {
            if (item.State == ManagedObjectState.Staged && item.StagedUntil <= now)
            {
                await objectStore.DeleteObjectAsync(item.StorageId, cancellationToken);
                item.State = ManagedObjectState.Orphaned;
                item.UpdatedAt = now;
                orphaned++;
                continue;
            }
            if (await HasMissingChunkAsync(item, cancellationToken) &&
                await MarkMissingAsync(item.Id, now, cancellationToken))
                missing++;
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        return new ManagedObjectReconciliationResult(orphaned, missing, candidates.Length);
    }

    private async Task<ManagedObjectReconciliationResult> ScanReadyObjectsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ready = dbContext.ManagedObjects.AsNoTracking()
            .Where(x => x.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile && x.State == ManagedObjectState.Ready);
        var upper = await ready.OrderByDescending(x => x.Id).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
        if (upper is not Guid lastId) return new(0, 0, 0);

        var candidates = ready.Where(x => x.Id.CompareTo(lastId) <= 0);
        Guid? cursor = null;
        var checkedCount = 0;
        var missing = 0;
        while (true)
        {
            var remaining = cursor is Guid after ? candidates.Where(x => x.Id.CompareTo(after) > 0) : candidates;
            var page = await SelectPresenceCandidates(remaining.OrderBy(x => x.Id).Take(PresenceObjectPageSize))
                .ToArrayAsync(cancellationToken);
            foreach (var item in page)
            {
                if (await HasMissingChunkAsync(item, cancellationToken) &&
                    await MarkMissingAsync(item.Id, now, cancellationToken))
                    missing++;
            }

            checkedCount += page.Length;
            if (page.Length < PresenceObjectPageSize) return new(0, missing, checkedCount);
            cursor = page[^1].Id;
        }
    }

    private async Task ExpireDueSessionsAsync(DateTimeOffset now, bool legacyReclamationEnabled, CancellationToken cancellationToken)
    {
        var due = dbContext.ManagedTransferSessions
            .Where(x => x.State == ManagedTransferSessionState.Active && x.ExpiresAt <= now);
        var upper = await due.OrderByDescending(x => x.Id)
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
        if (upper is not Guid lastId) return;

        var candidates = due.Where(x => x.Id.CompareTo(lastId) <= 0);
        Guid? cursor = null;
        while (true)
        {
            var remaining = cursor is Guid after ? candidates.Where(x => x.Id.CompareTo(after) > 0) : candidates;
            var page = await remaining.OrderBy(x => x.Id).Select(x => x.Id)
                .Take(ExpiryPageSize).ToArrayAsync(cancellationToken);
            foreach (var sessionId in page)
            {
                await dbContext.ExecuteInTransactionAsync(async ct =>
                {
                    var lockKey = ManagedTransferService.SessionLockKey(sessionId);
                    if (legacyReclamationEnabled)
                        await dbContext.AcquireTransactionLockAsync(lockKey, ct);
                    else if (!await dbContext.TryAcquireTransactionLockAsync(lockKey, ct))
                        return 0;
                    return await due.Where(x => x.Id == sessionId)
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(x => x.State, ManagedTransferSessionState.Expired)
                            .SetProperty(x => x.Revision, x => x.Revision + 1)
                            .SetProperty(x => x.UpdatedAt, now), ct);
                }, cancellationToken);
            }

            if (page.Length < ExpiryPageSize) return;
            cursor = page[^1];
        }
    }

    private Task<bool> MarkMissingAsync(Guid objectId, DateTimeOffset now, CancellationToken cancellationToken)
        => dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await ManagedObjectLifecycle.LockAsync(dbContext, objectId, ct);
            var ready = ManagedObjectLifecycle.Unclaimed(dbContext)
                .Where(x => x.Id == objectId && x.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile &&
                    x.State == ManagedObjectState.Ready);
            var item = await SelectPresenceCandidates(ready).SingleOrDefaultAsync(ct);
            if (item is null || !await HasMissingChunkAsync(item, ct)) return false;
            return await ready
                .Where(x => x.EncryptionGeneration == item.EncryptionGeneration && x.StorageId == item.StorageId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.State, ManagedObjectState.Missing)
                    .SetProperty(x => x.UpdatedAt, now), ct) == 1;
        }, cancellationToken);

    private static IQueryable<PresenceCandidate> SelectPresenceCandidates(IQueryable<ManagedObject> objects)
        => objects.Select(x => new PresenceCandidate(x.Id, x.StorageId, x.ChunkCount, x.EncryptionGeneration));

    private async Task<bool> HasMissingChunkAsync(PresenceCandidate item, CancellationToken cancellationToken)
    {
        var chunks = dbContext.ManagedObjectChunks.AsNoTracking().Where(x => x.ManagedObjectId == item.Id);
        int? cursor = null;
        var presentCount = 0;
        while (true)
        {
            var remaining = cursor is int after ? chunks.Where(x => x.ChunkIndex > after) : chunks;
            var page = await remaining.OrderBy(x => x.ChunkIndex).Take(PresenceChunkPageSize)
                .Select(x => new { x.ChunkIndex, x.LocatorFormat, x.Id }).ToArrayAsync(cancellationToken);
            foreach (var chunk in page)
            {
                var address = ManagedChunkAddress.ForChunk(item.StorageId, chunk.ChunkIndex, chunk.LocatorFormat, chunk.Id);
                if (!await objectStore.ChunkExistsAsync(address, cancellationToken)) return true;
                if (chunk.ChunkIndex >= 0 && chunk.ChunkIndex < item.ChunkCount) presentCount++;
            }

            if (page.Length < PresenceChunkPageSize) return presentCount < item.ChunkCount;
            cursor = page[^1].ChunkIndex;
        }
    }

    private async Task<bool> HasMissingChunkAsync(ManagedObject item, CancellationToken cancellationToken)
    {
        foreach (var chunk in item.Chunks)
        {
            if (!await objectStore.ChunkExistsAsync(ManagedChunkAddress.ForChunk(item.StorageId, chunk), cancellationToken))
                return true;
        }
        return item.Chunks.Count(chunk => chunk.ChunkIndex >= 0 && chunk.ChunkIndex < item.ChunkCount) < item.ChunkCount;
    }

    private sealed record PresenceCandidate(Guid Id, string StorageId, int ChunkCount, int EncryptionGeneration);
}
