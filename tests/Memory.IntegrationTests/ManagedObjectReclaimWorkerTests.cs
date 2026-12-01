using System.Data;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Memory.IntegrationTests;

public sealed class ManagedObjectReclaimWorkerTests(ManagedObjectReclaimWorkerTests.PostgresFixture fixture)
    : IClassFixture<ManagedObjectReclaimWorkerTests.PostgresFixture>
{
    private const string Digest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly Guid SeedOwner = new("73000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset InitialTime = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(7);

    [DockerRequiredFact]
    public async Task Staged_expiry_defers_live_uploads_retained_references_and_objects_outside_its_scope()
    {
        var ct = CancellationToken.None;
        var active = await SeedAsync(0, ct, staged: true);
        var attached = await SeedAsync(1, ct, staged: true);
        var unexpired = await SeedAsync(0, ct, staged: true);
        var secret = await SeedAsync(0, ct, staged: true);
        await using (var scope = fixture.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var activeObject = await db.ManagedObjects.SingleAsync(item => item.Id == active.ObjectId, ct);
            db.ManagedTransferSessions.Add(new ManagedTransferSession
            {
                ManagedObjectId = active.ObjectId,
                TenantId = activeObject.TenantId,
                OwnerUserId = activeObject.OwnerUserId,
                ActorId = SeedOwner.ToString("D"),
                ProjectId = active.ProjectId,
                CapabilityHash = Digest,
                Operation = ManagedTransferOperation.Upload,
                Purpose = "synthetic live upload",
                MaxBytes = 1,
                MaxConcurrency = 1,
                MaxBytesPerSecond = 64 * 1024,
                ExpiresAt = InitialTime.AddMinutes(1),
                CreatedAt = InitialTime,
                UpdatedAt = InitialTime
            });
            var later = await db.ManagedObjects.SingleAsync(item => item.Id == unexpired.ObjectId, ct);
            later.StagedUntil = InitialTime.AddHours(1);
            var otherDomain = await db.ManagedObjects.SingleAsync(item => item.Id == secret.ObjectId, ct);
            otherDomain.SecurityDomain = ManagedObjectSecurityDomain.Secret;
            await db.SaveChangesAsync(ct);
        }

        var provider = new SyntheticStore((_, _) => throw new InvalidOperationException("Unexpected physical reclamation."));
        var worker = new ManagedObjectReclaimWorker(fixture.ScopeFactory, provider, new MutableClock(InitialTime));
        foreach (var seed in new[] { active, attached, unexpired, secret })
            (await worker.ReclaimStagedExpiryAsync(seed.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.Deferred);

        provider.Count.Should().Be(0);
        await using var verify = fixture.Services.CreateAsyncScope();
        var persisted = verify.ServiceProvider.GetRequiredService<MemoryDbContext>();
        Guid[] ids = [active.ObjectId, attached.ObjectId, unexpired.ObjectId, secret.ObjectId];
        (await persisted.ManagedObjectReclaimClaims.AnyAsync(claim => ids.Contains(claim.ManagedObjectId), ct)).Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Staged_expiry_preserves_the_claim_on_outage_and_retries_confirmed_absence()
    {
        var ct = CancellationToken.None;
        var seed = await SeedAsync(0, ct, staged: true);
        var clock = new MutableClock(InitialTime);
        var root = Directory.CreateTempSubdirectory("contexthub-staged-reclaim-");
        try
        {
            var store = new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions
            {
                Enabled = true,
                RootPath = Path.Combine(root.FullName, "reachable-store")
            }));
            var worker = new ManagedObjectReclaimWorker(fixture.ScopeFactory, store, clock);
            (await worker.ReclaimStagedExpiryAsync(seed.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.RetryableFailure);
            var durable = await ReadClaimAsync();
            durable.Kind.Should().Be(ManagedObjectReclaimKind.StagedExpiry);
            durable.AttemptId.Should().BeNull();
            durable.AttemptCount.Should().Be(1);

            await store.PutChunkAsync(seed.StorageId, 0, new byte[] { 1 }, ct);
            var uncertain = new SyntheticStore(async (storageId, token) =>
            {
                storageId.Should().Be(seed.StorageId);
                await using var verify = fixture.Services.CreateAsyncScope();
                var db = verify.ServiceProvider.GetRequiredService<MemoryDbContext>();
                await using var observer = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
                await ManagedObjectLifecycle.LockAsync(db, seed.ObjectId, token);
                var claim = await db.ManagedObjectReclaimClaims.AsNoTracking().SingleAsync(x => x.ManagedObjectId == seed.ObjectId, token);
                claim.ClaimId.Should().Be(durable.ClaimId);
                claim.AttemptId.Should().NotBeNull();
                claim.AttemptCount.Should().Be(2);
                await observer.CommitAsync(token);
                await store.DeleteObjectAsync(storageId, token);
                throw new IOException("Synthetic loss of the deletion response.");
            });
            var interrupted = new ManagedObjectReclaimWorker(fixture.ScopeFactory, uncertain, clock);
            (await interrupted.ReclaimStagedExpiryAsync(seed.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.RetryableFailure);
            (await ReadClaimAsync()).ClaimId.Should().Be(durable.ClaimId);
            (await store.ChunkExistsAsync(seed.StorageId, 0, ct)).Should().BeFalse();

            (await worker.ReclaimStagedExpiryAsync(seed.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.Completed);
            (await worker.ReclaimStagedExpiryAsync(seed.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.Deferred);
            await using var final = fixture.Services.CreateAsyncScope();
            var persisted = final.ServiceProvider.GetRequiredService<MemoryDbContext>();
            (await persisted.ManagedObjects.AsNoTracking().SingleAsync(x => x.Id == seed.ObjectId, ct)).State.Should().Be(ManagedObjectState.Orphaned);
            (await persisted.ManagedObjectReclaimClaims.AnyAsync(x => x.ManagedObjectId == seed.ObjectId, ct)).Should().BeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }

        async Task<ManagedObjectReclaimClaim> ReadClaimAsync()
        {
            await using var scope = fixture.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            (await db.ManagedObjects.AsNoTracking().SingleAsync(x => x.Id == seed.ObjectId, ct)).State.Should().Be(ManagedObjectState.Staged);
            return await db.ManagedObjectReclaimClaims.AsNoTracking().SingleAsync(x => x.ManagedObjectId == seed.ObjectId, ct);
        }
    }

    [DockerRequiredFact]
    public async Task Disabled_legacy_reconciler_leaves_the_provider_and_pending_receipt_untouched()
    {
        var ct = CancellationToken.None;
        var seed = await SeedAsync(aliasCount: 1, ct);
        var provider = new SyntheticStore((_, _) => throw new InvalidOperationException("Unexpected physical reclamation."));
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var reconciler = new ManagedFileDeletionReconciler(db, provider, new MutableClock(InitialTime),
            Options.Create(new ManagedTransferOptions { LegacyPhysicalReclamationEnabled = false }));

        (await reconciler.RunAsync(ct)).Should().Be(0);

        provider.Count.Should().Be(0);
        var receipt = await db.FileDeletionRecords.AsNoTracking().SingleAsync(x => x.ManagedObjectId == seed.ObjectId, ct);
        receipt.State.Should().Be(FileDeletionState.PhysicalDeletePending);
        receipt.PrimaryDeletedAt.Should().BeNull();
    }

    [DockerRequiredFact]
    public async Task Primary_delete_uses_a_committed_claim_outside_the_lock_and_settles_each_exact_receipt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var seed = await SeedAsync(aliasCount: 2, ct);
        var provider = new SyntheticStore(async (storageId, token) =>
        {
            storageId.Should().Be(seed.StorageId);
            await using var scope = fixture.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            await using var observer = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            await ManagedObjectLifecycle.LockAsync(db, seed.ObjectId, token);
            var claim = await db.ManagedObjectReclaimClaims.AsNoTracking().SingleAsync(x => x.ManagedObjectId == seed.ObjectId, token);
            claim.Kind.Should().Be(ManagedObjectReclaimKind.FilePrimary);
            claim.AttemptId.Should().NotBeNull();
            claim.AttemptCount.Should().Be(1);
            (await db.FileDeletionRecords.CountAsync(x => x.ManagedObjectId == seed.ObjectId &&
                x.State == FileDeletionState.PhysicalDeletePending, token)).Should().Be(2);
            await observer.CommitAsync(token);
        });
        var worker = new ManagedObjectReclaimWorker(fixture.ScopeFactory, provider, new MutableClock(InitialTime));

        (await worker.ReclaimFilePrimaryAsync(seed.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.Completed);
        (await worker.ReclaimFilePrimaryAsync(seed.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.Deferred);
        provider.Count.Should().Be(1);
        await using var verify = fixture.Services.CreateAsyncScope();
        var persisted = verify.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var item = await persisted.ManagedObjects.AsNoTracking().SingleAsync(x => x.Id == seed.ObjectId, ct);
        item.State.Should().Be(ManagedObjectState.Tombstoned);
        item.TombstonedAt.Should().NotBeNull();
        (await persisted.ManagedObjectReclaimClaims.AnyAsync(x => x.ManagedObjectId == seed.ObjectId, ct)).Should().BeFalse();
        var records = await persisted.FileDeletionRecords.AsNoTracking().Where(x => x.ManagedObjectId == seed.ObjectId).ToArrayAsync(ct);
        records.Should().HaveCount(2).And.OnlyContain(x => x.State == FileDeletionState.PrimaryDeleted &&
            x.PrimaryDeletedAt == item.TombstonedAt && x.FullyExpiredAt == null && x.VerifiedAt == null);
        records.Sum(x => x.AttemptCount).Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Retention_live_references_scope_and_incomplete_receipts_defer_without_provider_access()
    {
        var ct = CancellationToken.None;
        var held = await SeedAsync(2, ct);
        var liveRepresentation = await SeedAsync(1, ct);
        var wrongProject = await SeedAsync(1, ct);
        var wrongOwner = await SeedAsync(1, ct);
        var missingTicket = await SeedAsync(2, ct);
        var heldUntil = await SeedAsync(1, ct);
        var staleGeneration = await SeedAsync(1, ct);
        var legacy = await SeedAsync(1, ct);
        await using (var setup = fixture.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            db.FileRelations.Add(new FileRelation
            {
                FileAssetId = held.AssetIds[^1],
                Kind = FileRelationKind.SecurityHold,
                TargetId = "synthetic-hold",
                TargetProjectId = held.ProjectId,
                Purpose = "synthetic retention",
                CreatedAt = InitialTime
            });
            db.FileRepresentations.Add(new FileRepresentation
            {
                FileVersionId = liveRepresentation.VersionIds[0],
                ManagedObjectId = liveRepresentation.ObjectId,
                Kind = FileRepresentationKind.Preview,
                Classification = FileClassification.Restricted,
                SourceClassificationRevision = 1,
                ContentHash = Digest,
                CreatedAt = InitialTime
            });
            var asset = await db.FileAssets.SingleAsync(x => x.Id == wrongProject.AssetIds[0], ct);
            asset.ProjectId = "different-project";
            var foreignAsset = await db.FileAssets.SingleAsync(x => x.Id == wrongOwner.AssetIds[0], ct);
            var username = $"synthetic-{Guid.NewGuid():N}";
            var differentOwner = new TenantUser
            {
                TenantId = foreignAsset.TenantId!.Value,
                Username = username,
                DisplayName = "Synthetic different owner",
                Email = username + "@example.test",
                PasswordHash = "synthetic",
                Role = TenantUserRole.Member,
                Status = TenantUserStatus.Active,
                CreatedAt = InitialTime,
                UpdatedAt = InitialTime
            };
            db.TenantUsers.Add(differentOwner);
            await db.SaveChangesAsync(ct);
            foreignAsset.OwnerUserId = differentOwner.Id;
            db.FileDeletionRecords.Remove(await db.FileDeletionRecords.SingleAsync(x => x.FileAssetId == missingTicket.AssetIds[1], ct));
            var futureRecord = await db.FileDeletionRecords.SingleAsync(x => x.ManagedObjectId == heldUntil.ObjectId, ct);
            futureRecord.RetainUntil = InitialTime.AddDays(1);
            var legacyObject = await db.ManagedObjects.SingleAsync(x => x.Id == legacy.ObjectId, ct);
            legacyObject.State = ManagedObjectState.Tombstoned;
            legacyObject.TombstonedAt = InitialTime.AddMinutes(-1);
            db.ManagedObjectReclaimClaims.Add(new ManagedObjectReclaimClaim
            {
                ManagedObjectId = staleGeneration.ObjectId,
                ClaimId = Guid.NewGuid(),
                Kind = ManagedObjectReclaimKind.FilePrimary,
                EncryptionGeneration = 2,
                CreatedAt = InitialTime,
                UpdatedAt = InitialTime
            });
            await db.SaveChangesAsync(ct);
        }
        var provider = new SyntheticStore((_, _) => throw new InvalidOperationException("Unexpected synthetic provider operation."));
        var worker = new ManagedObjectReclaimWorker(fixture.ScopeFactory, provider, new MutableClock(InitialTime));
        var rejected = new[]
        {
            held.ObjectId, liveRepresentation.ObjectId, wrongProject.ObjectId,
            wrongOwner.ObjectId, missingTicket.ObjectId, heldUntil.ObjectId
        };

        foreach (var id in rejected)
            (await worker.ReclaimFilePrimaryAsync(id, ct)).Should().Be(ManagedObjectReclaimOutcome.Deferred);
        (await worker.ReclaimFilePrimaryAsync(staleGeneration.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.Deferred);
        (await InspectClaimAsync(staleGeneration.ObjectId, ct)).AttemptCount.Should().Be(0);
        (await worker.ReclaimFilePrimaryAsync(legacy.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.Completed);
        provider.Count.Should().Be(0);
        await using var verify = fixture.Services.CreateAsyncScope();
        var check = verify.ServiceProvider.GetRequiredService<MemoryDbContext>();
        (await check.ManagedObjectReclaimClaims.AnyAsync(x => rejected.Contains(x.ManagedObjectId), ct)).Should().BeFalse();
        var repaired = await check.FileDeletionRecords.AsNoTracking().SingleAsync(x => x.ManagedObjectId == legacy.ObjectId, ct);
        repaired.State.Should().Be(FileDeletionState.PrimaryDeleted);
        repaired.AttemptCount.Should().Be(0);
    }

    [DockerRequiredFact]
    public async Task Expired_attempt_cannot_publish_over_takeover_and_io_failure_retains_the_claim_for_retry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var seed = await SeedAsync(1, ct);
        var clock = new MutableClock(InitialTime);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var provider = new SyntheticStore(async (storageId, token) =>
        {
            storageId.Should().Be(seed.StorageId);
            switch (Interlocked.Increment(ref attempts))
            {
                case 1:
                    entered.SetResult();
                    await release.Task.WaitAsync(token);
                    break;
                case 2:
                    throw new IOException("Synthetic provider failure.");
            }
        });
        var worker = new ManagedObjectReclaimWorker(fixture.ScopeFactory, provider, clock);
        var stale = worker.ReclaimFilePrimaryAsync(seed.ObjectId, ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            var first = await InspectClaimAsync(seed.ObjectId, ct);
            first.AttemptId.Should().NotBeNull();
            (await worker.ReclaimFilePrimaryAsync(seed.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.Deferred);
            clock.Advance(TimeSpan.FromMinutes(6));
            (await worker.ReclaimFilePrimaryAsync(seed.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.RetryableFailure);
            var retained = await InspectClaimAsync(seed.ObjectId, ct);
            retained.ClaimId.Should().Be(first.ClaimId);
            retained.AttemptCount.Should().Be(2);
            retained.AttemptId.Should().BeNull();
            retained.LeaseExpiresAt.Should().BeNull();
            release.SetResult();
            (await stale).Should().Be(ManagedObjectReclaimOutcome.Deferred);
            (await InspectClaimAsync(seed.ObjectId, ct)).Should().BeEquivalentTo(retained);
            (await worker.ReclaimFilePrimaryAsync(seed.ObjectId, ct)).Should().Be(ManagedObjectReclaimOutcome.Completed);
            provider.Count.Should().Be(3);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAny(stale, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    }

    [DockerRequiredFact]
    public async Task Interrupted_provider_preserves_the_committed_attempt_and_pending_receipt()
    {
        using var interrupted = new CancellationTokenSource();
        var seed = await SeedAsync(1, CancellationToken.None);
        var provider = new SyntheticStore((_, token) =>
        {
            interrupted.Cancel();
            return Task.FromCanceled(token);
        });
        var worker = new ManagedObjectReclaimWorker(fixture.ScopeFactory, provider, new MutableClock(InitialTime));
        var reclaim = () => worker.ReclaimFilePrimaryAsync(seed.ObjectId, interrupted.Token);
        await reclaim.Should().ThrowAsync<OperationCanceledException>();
        (await worker.ReclaimFilePrimaryAsync(seed.ObjectId, CancellationToken.None)).Should().Be(ManagedObjectReclaimOutcome.Deferred);
        provider.Count.Should().Be(1);
        (await InspectClaimAsync(seed.ObjectId, CancellationToken.None)).AttemptId.Should().NotBeNull();
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var receipt = await db.FileDeletionRecords.AsNoTracking().SingleAsync(x => x.ManagedObjectId == seed.ObjectId);
        receipt.State.Should().Be(FileDeletionState.PhysicalDeletePending);
        receipt.PrimaryDeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task Ambient_transaction_is_rejected_before_opening_a_scope_or_calling_storage()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var provider = new SyntheticStore((_, _) => throw new InvalidOperationException("Unexpected synthetic provider operation."));
        var worker = new ManagedObjectReclaimWorker(services.GetRequiredService<IServiceScopeFactory>(), provider, new MutableClock(InitialTime));
        using var ambient = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        var reclaim = () => worker.ReclaimFilePrimaryAsync(Guid.NewGuid(), CancellationToken.None);
        await reclaim.Should().ThrowAsync<InvalidOperationException>().WithMessage("*requires an independent transaction*");
        provider.Count.Should().Be(0);
    }

    private async Task<ManagedObjectReclaimClaim> InspectClaimAsync(Guid objectId, CancellationToken ct)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        return await db.ManagedObjectReclaimClaims.AsNoTracking().SingleAsync(row => row.ManagedObjectId == objectId, ct);
    }

    private async Task<Seed> SeedAsync(int aliasCount, CancellationToken ct, bool staged = false)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking().SingleAsync(row => row.Id == SeedOwner, ct);
        var content = new ManagedObject
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = "reclaim-worker-" + Guid.NewGuid().ToString("N"),
            StorageId = new string('0', 32) + Guid.NewGuid().ToString("N"),
            State = staged ? ManagedObjectState.Staged : ManagedObjectState.Ready,
            PlaintextLength = 1,
            PlaintextSha256 = Digest,
            ChunkSize = 65536,
            ChunkCount = 1,
            KeyId = "synthetic-unwrapped",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            StagedUntil = InitialTime,
            CreatedAt = InitialTime.AddHours(-1),
            UpdatedAt = InitialTime
        };
        db.ManagedObjects.Add(content);
        var assetIds = new List<Guid>();
        var versionIds = new List<Guid>();
        var tickets = new List<FileDeletionRecord>();
        for (var i = 0; i < aliasCount; i++)
        {
            var asset = new FileAsset
            {
                TenantId = owner.TenantId,
                OwnerUserId = owner.Id,
                ProjectId = content.ProjectId,
                LogicalFileName = $"synthetic-{i}.txt",
                NormalizedFileName = $"synthetic-{i}.txt",
                State = FileAssetState.LogicalDeleted,
                CreatedByActorId = owner.Id.ToString("D"),
                CreatedAt = content.CreatedAt,
                UpdatedAt = InitialTime,
                DeletedAt = InitialTime
            };
            var version = new FileVersion
            {
                FileAssetId = asset.Id,
                ManagedObjectId = content.Id,
                VersionNumber = 1,
                ContentSha256 = Digest,
                DeduplicationScopeKey = new string('0', 32) + Guid.NewGuid().ToString("N"),
                Lifecycle = FileVersionLifecycle.LogicalDeleted,
                CreatedAt = asset.CreatedAt,
                UpdatedAt = InitialTime
            };
            db.FileAssets.Add(asset);
            db.FileVersions.Add(version);
            tickets.Add(new FileDeletionRecord
            {
                FileAssetId = asset.Id,
                ManagedObjectId = content.Id,
                State = FileDeletionState.PhysicalDeletePending,
                Reason = "synthetic primary deletion fixture",
                RequestId = Guid.NewGuid().ToString("N"),
                CreatedAt = InitialTime,
                UpdatedAt = InitialTime
            });
            assetIds.Add(asset.Id);
            versionIds.Add(version.Id);
        }
        await db.SaveChangesAsync(ct);
        db.FileDeletionRecords.AddRange(tickets);
        await db.SaveChangesAsync(ct);
        return new Seed(content.Id, content.StorageId, content.ProjectId, assetIds.ToArray(), versionIds.ToArray());
    }

    private sealed record Seed(Guid ObjectId, string StorageId, string ProjectId, Guid[] AssetIds, Guid[] VersionIds);

    private sealed class MutableClock(DateTimeOffset start) : IClock
    {
        private long ticks = start.Ticks;
        public DateTimeOffset UtcNow => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref ticks, elapsed.Ticks);
    }

    private sealed class SyntheticStore(Func<string, CancellationToken, Task> delete) : IManagedObjectStore
    {
        private int count;
        public int Count => Volatile.Read(ref count);

        public Task DeleteObjectAsync(string storageId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref count);
            return delete(storageId, cancellationToken);
        }

        public Task PutChunkAsync(string storageId, int chunkIndex, ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<int> ReadChunkAsync(string storageId, int chunkIndex, Memory<byte> destination, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<bool> ChunkExistsAsync(string storageId, int chunkIndex, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    public sealed class PostgresFixture : IAsyncLifetime
    {
        private PostgreSqlContainer? postgres;
        private NpgsqlDataSource? dataSource;
        public ServiceProvider Services { get; private set; } = null!;
        public IServiceScopeFactory ScopeFactory => Services.GetRequiredService<IServiceScopeFactory>();
        internal string ObserverConnectionString => postgres?.GetConnectionString()
            ?? throw new InvalidOperationException("The synthetic PostgreSQL fixture is not initialized.");

        public async Task InitializeAsync()
        {
            if (!DockerTestGate.Current.IsAvailable) return;
            postgres = new PostgreSqlBuilder("pgvector/pgvector:pg17")
                .WithName("context-hub-primary-reclaim-" + Guid.NewGuid().ToString("N"))
                .WithLabel("contexthub.test.scope", "managed-object-primary-reclaim")
                .WithPortBinding(5432, true)
                .WithDatabase("contexthub")
                .WithUsername("contexthub")
                .WithPassword("ContextHub_TestFixture_Only")
                .Build();
            await postgres.StartAsync();
            dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
            await new DatabaseMigrationHostedService(dataSource, NullLogger<DatabaseMigrationHostedService>.Instance)
                .StartAsync(CancellationToken.None);
            Services = new ServiceCollection()
                .AddDbContext<MemoryDbContext>(configuration => configuration.UseNpgsql(dataSource))
                .AddScoped<IApplicationDbContext>(provider => provider.GetRequiredService<MemoryDbContext>())
                .BuildServiceProvider();
        }

        public async Task DisposeAsync()
        {
            if (Services is not null) await Services.DisposeAsync();
            if (dataSource is not null) await dataSource.DisposeAsync();
            if (postgres is not null) await postgres.DisposeAsync();
        }
    }
}
