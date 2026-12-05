using System.Security.Cryptography;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Memory.IntegrationTests;

public sealed class ManagedStorageReconciliationTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Unavailable_root_preserves_object_metadata_and_recovery_distinguishes_missing_chunks()
    {
        var services = environment.GetFactory().Services;
        var fixture = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "managed-storage-tests", Guid.NewGuid().ToString("N")));
        var root = Path.Combine(fixture.FullName, "store");
        var settings = new ManagedObjectStorageOptions { Enabled = true, RootPath = root };
        var store = new FileSystemManagedObjectStore(Options.Create(settings));
        IManagedObjectStore reconciliationStore = store;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        using var setup = services.CreateScope();
        var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
        var clock = new ReconciliationClock(now);
        try
        {
            var ready = CreateObject(ManagedObjectState.Ready);
            var staged = CreateObject(ManagedObjectState.Staged);
            await db.ManagedObjects.AddRangeAsync(ready, staged);
            await db.SaveChangesAsync();
            await SeedChunkAsync(ready, 0);
            await SeedChunkAsync(staged, 0);
            await db.SaveChangesAsync();

            var dueDuringOutage = CreateSession(ManagedTransferSessionState.Active, now);
            var overdue = Enumerable.Range(0, ManagedObjectReconciliationService.ExpiryPageSize)
                .Select(_ => CreateSession(ManagedTransferSessionState.Active, now.AddMinutes(-1))).ToArray();
            var overdueIds = overdue.Select(session => session.Id).ToArray();
            var stillActive = CreateSession(ManagedTransferSessionState.Active, now.AddHours(1));
            var revoked = CreateSession(ManagedTransferSessionState.Revoked, now);
            db.ManagedTransferSessions.AddRange(dueDuringOutage, stillActive, revoked);
            db.ManagedTransferSessions.AddRange(overdue);
            await db.SaveChangesAsync();

            settings.RootPath = Path.Combine(fixture.FullName, "offline-store");
            var probe = () => store.ChunkExistsAsync(ready.StorageId, 0, CancellationToken.None);
            var delete = () => store.DeleteObjectAsync(staged.StorageId, CancellationToken.None);
            await probe.Should().ThrowAsync<IOException>().WithMessage("Managed object storage is unavailable.");
            await delete.Should().ThrowAsync<IOException>().WithMessage("Managed object storage is unavailable.");

            var dueIds = overdueIds.Append(dueDuringOutage.Id).ToArray();
            var lockedId = await db.ManagedTransferSessions.AsNoTracking().Where(session => dueIds.Contains(session.Id))
                .OrderBy(session => session.Id).Select(session => session.Id).FirstAsync();
            var lockedSession = overdue.Append(dueDuringOutage).Single(session => session.Id == lockedId);
            using (var lockedScope = services.CreateScope())
            {
                var lockedDb = lockedScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await using var held = await lockedDb.Database.BeginTransactionAsync(deadline.Token);
                await lockedDb.AcquireTransactionLockAsync($"managed-transfer:{lockedId:D}", deadline.Token);

                await FluentActions.Awaiting(() => Run(new() { LegacyPhysicalReclamationEnabled = false }, deadline.Token))
                    .Should().ThrowAsync<IOException>().WithMessage("Managed object storage is unavailable.");
                await AssertSessionUnchangedAsync(lockedSession);
                (await db.ManagedTransferSessions.AsNoTracking().CountAsync(session => dueIds.Contains(session.Id) &&
                    session.Id != lockedId && session.State == ManagedTransferSessionState.Expired &&
                    session.Revision == lockedSession.Revision + 1 && session.UpdatedAt == now))
                    .Should().Be(ManagedObjectReconciliationService.ExpiryPageSize);
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                await FluentActions.Awaiting(() => Run(new())).Should().ThrowAsync<IOException>()
                    .WithMessage("Managed object storage is unavailable.");
                (await ReadState(ready.Id)).Should().Be(ManagedObjectState.Ready);
                (await ReadState(staged.Id)).Should().Be(ManagedObjectState.Staged);

                var expiredDuringOutage = await ReadSession(dueDuringOutage.Id);
                expiredDuringOutage.State.Should().Be(ManagedTransferSessionState.Expired);
                expiredDuringOutage.Revision.Should().Be(dueDuringOutage.Revision + 1);
                expiredDuringOutage.UpdatedAt.Should().Be(now);
                var expiredPages = await db.ManagedTransferSessions.AsNoTracking()
                    .Where(session => overdueIds.Contains(session.Id)).ToArrayAsync();
                expiredPages.Should().HaveCount(overdue.Length).And.OnlyContain(session =>
                    session.State == ManagedTransferSessionState.Expired &&
                    session.Revision == dueDuringOutage.Revision + 1 && session.UpdatedAt == now);
                await AssertSessionUnchangedAsync(stillActive);
                await AssertSessionUnchangedAsync(revoked);
            }

            settings.RootPath = root;
            var readySecret = CreateObject(ManagedObjectState.Ready);
            var stagedSecret = CreateObject(ManagedObjectState.Staged);
            readySecret.SecurityDomain = ManagedObjectSecurityDomain.Secret;
            stagedSecret.SecurityDomain = ManagedObjectSecurityDomain.Secret;
            db.ManagedObjects.AddRange(readySecret, stagedSecret);
            await SeedChunkAsync(readySecret, 0, present: false);
            await db.SaveChangesAsync();
            reconciliationStore = new DomainGuardedStore(store, [readySecret.StorageId, stagedSecret.StorageId]);

            (await store.ChunkExistsAsync(ready.StorageId, 0, CancellationToken.None)).Should().BeTrue();
            (await store.ChunkExistsAsync(staged.StorageId, 0, CancellationToken.None)).Should().BeTrue();
            (await Run(new() { LegacyPhysicalReclamationEnabled = false })).Should().Be(new ManagedObjectReconciliationResult(0, 0, 1));
            await AssertObjectUnchangedAsync(readySecret);
            await AssertObjectUnchangedAsync(stagedSecret);
            (await ReadState(staged.Id)).Should().Be(ManagedObjectState.Staged);
            (await store.ChunkExistsAsync(staged.StorageId, 0, CancellationToken.None)).Should().BeTrue();
            (await Run(new() { LegacyPhysicalReclamationEnabled = true })).Should().Be(new ManagedObjectReconciliationResult(1, 0, 2));
            await AssertObjectUnchangedAsync(readySecret);
            await AssertObjectUnchangedAsync(stagedSecret);
            (await ReadState(ready.Id)).Should().Be(ManagedObjectState.Ready);
            (await ReadState(staged.Id)).Should().Be(ManagedObjectState.Orphaned);
            (await store.ChunkExistsAsync(staged.StorageId, 0, CancellationToken.None)).Should().BeFalse();
            await delete();

            await store.DeleteObjectAsync(ready.StorageId, CancellationToken.None);
            var claim = new ManagedObjectReclaimClaim
            {
                ManagedObjectId = ready.Id,
                ClaimId = Guid.NewGuid(),
                Kind = ManagedObjectReclaimKind.FilePrimary,
                EncryptionGeneration = ready.EncryptionGeneration,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.ManagedObjectReclaimClaims.Add(claim);
            await db.SaveChangesAsync();
            (await Run(new() { LegacyPhysicalReclamationEnabled = false })).Should().Be(new ManagedObjectReconciliationResult(0, 0, 1));
            (await ReadState(ready.Id)).Should().Be(ManagedObjectState.Ready);
            db.ManagedObjectReclaimClaims.Remove(claim);
            await db.SaveChangesAsync();

            (await Run(new() { LegacyPhysicalReclamationEnabled = false })).Should().Be(new ManagedObjectReconciliationResult(0, 1, 1));
            (await ReadState(ready.Id)).Should().Be(ManagedObjectState.Missing);

            var expiring = CreateSession(ManagedTransferSessionState.Active, now);
            db.ManagedTransferSessions.Add(expiring);
            await db.SaveChangesAsync();
            var reconciliationOptions = new ManagedTransferOptions { LegacyPhysicalReclamationEnabled = false };
            await Task.WhenAll(Run(reconciliationOptions), Run(reconciliationOptions));
            var expired = await ReadSession(expiring.Id);
            expired.State.Should().Be(ManagedTransferSessionState.Expired);
            expired.Revision.Should().Be(expiring.Revision + 1);
            (await ReadSession(dueDuringOutage.Id)).Revision.Should().Be(dueDuringOutage.Revision + 1);
            await AssertSessionUnchangedAsync(stillActive);
            await AssertSessionUnchangedAsync(revoked);

            var emptyManifest = CreateObject(ManagedObjectState.Ready);
            var partialManifest = CreateObject(ManagedObjectState.Ready, chunkCount: 2);
            var completeManifest = CreateObject(ManagedObjectState.Ready, chunkCount: 2);
            db.ManagedObjects.AddRange(emptyManifest, partialManifest, completeManifest);
            await SeedChunkAsync(partialManifest, 0);
            await SeedChunkAsync(completeManifest, 0);
            await SeedChunkAsync(completeManifest, 1);
            var manifestClaim = new ManagedObjectReclaimClaim
            {
                ManagedObjectId = emptyManifest.Id,
                ClaimId = Guid.NewGuid(),
                Kind = ManagedObjectReclaimKind.FilePrimary,
                EncryptionGeneration = emptyManifest.EncryptionGeneration,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.ManagedObjectReclaimClaims.Add(manifestClaim);
            await db.SaveChangesAsync();

            (await Run(reconciliationOptions)).Should().Be(new ManagedObjectReconciliationResult(0, 1, 3));
            (await ReadState(partialManifest.Id)).Should().Be(ManagedObjectState.Missing);
            (await ReadState(emptyManifest.Id)).Should().Be(ManagedObjectState.Ready);
            (await ReadState(completeManifest.Id)).Should().Be(ManagedObjectState.Ready);
            (await store.ChunkExistsAsync(partialManifest.StorageId, 0, CancellationToken.None)).Should().BeTrue();

            db.ManagedObjectReclaimClaims.Remove(manifestClaim);
            await db.SaveChangesAsync();
            (await Run(reconciliationOptions)).Should().Be(new ManagedObjectReconciliationResult(0, 1, 2));
            (await ReadState(emptyManifest.Id)).Should().Be(ManagedObjectState.Missing);

            (await Run(reconciliationOptions)).Should().Be(new ManagedObjectReconciliationResult(0, 0, 1));
            (await ReadState(completeManifest.Id)).Should().Be(ManagedObjectState.Ready);

            var pagedObjects = Enumerable.Range(0, ManagedObjectReconciliationService.PresenceObjectPageSize)
                .Select(_ => CreateObject(ManagedObjectState.Ready)).ToArray();
            var tail = CreateObject(ManagedObjectState.Ready, ManagedObjectReconciliationService.PresenceChunkPageSize + 1);
            tail.Id = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
            db.ManagedObjects.AddRange(pagedObjects);
            db.ManagedObjects.Add(tail);
            foreach (var item in pagedObjects)
                await SeedChunkAsync(item, 0);
            for (var index = 0; index < tail.ChunkCount; index++)
                await SeedChunkAsync(tail, index, present: index < tail.ChunkCount - 1);
            await db.SaveChangesAsync();

            (await Run(reconciliationOptions)).Should().Be(new ManagedObjectReconciliationResult(0, 1, pagedObjects.Length + 2));
            (await ReadState(tail.Id)).Should().Be(ManagedObjectState.Missing);
            (await Run(reconciliationOptions)).Should().Be(new ManagedObjectReconciliationResult(0, 0, pagedObjects.Length + 1));

            async Task AssertSessionUnchangedAsync(ManagedTransferSession expected)
            {
                var actual = await ReadSession(expected.Id);
                actual.State.Should().Be(expected.State);
                actual.Revision.Should().Be(expected.Revision);
                actual.UpdatedAt.Should().Be(expected.UpdatedAt);
            }

            Task<ManagedTransferSession> ReadSession(Guid id)
                => db.ManagedTransferSessions.AsNoTracking().SingleAsync(item => item.Id == id);

            ManagedTransferSession CreateSession(ManagedTransferSessionState state, DateTimeOffset expiresAt) => new()
            {
                ManagedObjectId = staged.Id,
                TenantId = owner.TenantId,
                OwnerUserId = owner.Id,
                ProjectId = staged.ProjectId,
                ActorId = owner.Id.ToString("D"),
                CapabilityHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
                Operation = ManagedTransferOperation.Upload,
                Purpose = "verify session expiry",
                MaxBytes = 8,
                MaxConcurrency = 1,
                MaxBytesPerSecond = 64 * 1024,
                State = state,
                ExpiresAt = expiresAt,
                CreatedAt = now.AddHours(-1),
                UpdatedAt = now.AddHours(-1)
            };
        }
        finally
        {
            fixture.Delete(recursive: true);
        }

        async Task SeedChunkAsync(ManagedObject item, int index, bool present = true)
        {
            var length = index == item.ChunkCount - 1 ? 8 : item.ChunkSize;
            var opaque = RandomNumberGenerator.GetBytes(length);
            var hash = Convert.ToHexString(SHA256.HashData(opaque)).ToLowerInvariant();
            if (present)
                await store.PutChunkAsync(item.StorageId, index, opaque, CancellationToken.None);
            db.ManagedObjectChunks.Add(new ManagedObjectChunk
            {
                ManagedObjectId = item.Id,
                ChunkIndex = index,
                PlaintextOffset = (long)index * item.ChunkSize,
                PlaintextLength = length,
                CiphertextLength = length,
                Nonce = RandomNumberGenerator.GetBytes(12),
                AuthenticationTag = new byte[16],
                PlaintextSha256 = hash,
                CiphertextSha256 = hash,
                CreatedAt = now
            });
        }

        ManagedObject CreateObject(ManagedObjectState state, int chunkCount = 1) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = "managed-storage-reconciliation-test",
            State = state,
            StorageId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
            PlaintextLength = (chunkCount - 1L) * 64 * 1024 + 8,
            ChunkSize = 64 * 1024,
            ChunkCount = chunkCount,
            KeyId = "synthetic-opaque-chunk",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            StagedUntil = now.AddMinutes(-1),
            CreatedAt = now.AddHours(-1),
            UpdatedAt = now.AddHours(-1)
        };

        async Task<ManagedObjectReconciliationResult> Run(ManagedTransferOptions transferOptions, CancellationToken cancellationToken = default)
        {
            using var scope = services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            return await new ManagedObjectReconciliationService(context, reconciliationStore, clock, Options.Create(transferOptions))
                .RunAsync(cancellationToken);
        }

        async Task AssertObjectUnchangedAsync(ManagedObject expected)
        {
            var actual = await db.ManagedObjects.AsNoTracking().SingleAsync(item => item.Id == expected.Id);
            actual.State.Should().Be(expected.State);
            actual.UpdatedAt.Should().Be(expected.UpdatedAt);
        }

        async Task<ManagedObjectState> ReadState(Guid id)
        {
            var item = await db.ManagedObjects.AsNoTracking().SingleAsync(item => item.Id == id);
            return item.State;
        }
    }

    private sealed class DomainGuardedStore(IManagedObjectStore inner, string[] excludedStorageIds) : IManagedObjectStore
    {
        public Task<bool> ChunkExistsAsync(string storageId, int chunkIndex, CancellationToken cancellationToken)
            => ChunkExistsAsync(new ManagedChunkAddress(storageId, chunkIndex), cancellationToken);

        public Task<bool> ChunkExistsAsync(ManagedChunkAddress address, CancellationToken cancellationToken)
        {
            AssertFileDomain(address.StorageId);
            return inner.ChunkExistsAsync(address, cancellationToken);
        }

        public Task DeleteObjectAsync(string storageId, CancellationToken cancellationToken)
        {
            AssertFileDomain(storageId);
            return inner.DeleteObjectAsync(storageId, cancellationToken);
        }

        public Task PutChunkAsync(string storageId, int chunkIndex, ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<int> ReadChunkAsync(string storageId, int chunkIndex, Memory<byte> destination, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        private void AssertFileDomain(string storageId)
            => excludedStorageIds.Should().NotContain(storageId, "file reconciliation must not access Secret storage");
    }

    private sealed class ReconciliationClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }
}
