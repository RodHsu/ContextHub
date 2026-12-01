using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Memory.IntegrationTests;

public sealed class ManagedObjectReclaimReconcilerTests(ManagedObjectReclaimWorkerTests.PostgresFixture fixture)
    : IClassFixture<ManagedObjectReclaimWorkerTests.PostgresFixture>
{
    [DockerRequiredFact]
    public async Task Reclaim_batches_prioritize_durable_claims_and_page_fresh_objects_without_starvation()
    {
        var ct = CancellationToken.None;
        var now = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking()
            .SingleAsync(user => user.Id == new Guid("73000000-0000-0000-0000-000000000001"), ct);
        var fresh = Enumerable.Range(1, ManagedObjectReclaimReconciler.PageSize + 2).Select(CreateStaged).ToArray();
        var stalled = CreateStaged(101);
        var active = CreateStaged(102);
        db.ManagedObjects.AddRange(fresh.Append(stalled).Append(active));
        var retry = new ManagedObjectReclaimClaim
        {
            ManagedObjectId = stalled.Id,
            ClaimId = Guid.NewGuid(),
            Kind = ManagedObjectReclaimKind.StagedExpiry,
            EncryptionGeneration = stalled.EncryptionGeneration,
            CreatedAt = now.AddMinutes(-1),
            UpdatedAt = now.AddMinutes(-1)
        };
        db.ManagedObjectReclaimClaims.AddRange(retry, new ManagedObjectReclaimClaim
        {
            ManagedObjectId = active.Id,
            ClaimId = Guid.NewGuid(),
            Kind = ManagedObjectReclaimKind.StagedExpiry,
            EncryptionGeneration = active.EncryptionGeneration,
            AttemptId = Guid.NewGuid(),
            LeaseExpiresAt = now.AddMinutes(2),
            AttemptCount = 1,
            CreatedAt = now.AddMinutes(-1),
            UpdatedAt = now.AddMinutes(-1)
        });
        await db.SaveChangesAsync(ct);

        var clock = new FixedClock(now);
        var store = new ReclaimStore(stalled.StorageId);
        var worker = new ManagedObjectReclaimWorker(fixture.ScopeFactory, store, clock);
        var reconciler = new ManagedObjectReclaimReconciler(fixture.ScopeFactory, worker, clock,
            NullLogger<ManagedObjectReclaimReconciler>.Instance);

        (await reconciler.RunAsync(ct)).Should().Be(new ManagedObjectReclaimBatchResult(9, 8, 0, 1));
        store.Deletes.Should().Equal(fresh.Take(8).Select(item => item.StorageId).Prepend(stalled.StorageId));
        store.Deletes.Clear();
        (await reconciler.RunAsync(ct)).Should().Be(new ManagedObjectReclaimBatchResult(3, 2, 0, 1));
        store.Deletes.Should().Equal(fresh.Skip(8).Select(item => item.StorageId).Prepend(stalled.StorageId));

        var stored = await db.ManagedObjectReclaimClaims.AsNoTracking().SingleAsync(x => x.ManagedObjectId == stalled.Id, ct);
        stored.ClaimId.Should().Be(retry.ClaimId);
        stored.AttemptCount.Should().Be(2);
        (await db.ManagedObjects.AsNoTracking().CountAsync(x => x.State == ManagedObjectState.Orphaned, ct)).Should().Be(fresh.Length);

        ManagedObject CreateStaged(int order) => new()
        {
            Id = new Guid(order, 0, 0, new byte[8]),
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = "managed-reclaim-batch-test",
            StorageId = order.ToString("x64"),
            State = ManagedObjectState.Staged,
            PlaintextLength = 1,
            ChunkSize = 65536,
            ChunkCount = 1,
            KeyId = "synthetic-unwrapped",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            StagedUntil = now,
            CreatedAt = now.AddHours(-1),
            UpdatedAt = now
        };
    }

    private sealed class FixedClock(DateTimeOffset time) : IClock
    {
        public DateTimeOffset UtcNow { get; } = time;
    }

    private sealed class ReclaimStore(string unavailableStorageId) : IManagedObjectStore
    {
        public List<string> Deletes { get; } = [];

        public Task DeleteObjectAsync(string storageId, CancellationToken cancellationToken)
        {
            Deletes.Add(storageId);
            return storageId == unavailableStorageId
                ? Task.FromException(new IOException("Synthetic provider outage."))
                : Task.CompletedTask;
        }

        public Task PutChunkAsync(string storageId, int chunkIndex, ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<int> ReadChunkAsync(string storageId, int chunkIndex, Memory<byte> destination, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<bool> ChunkExistsAsync(string storageId, int chunkIndex, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
