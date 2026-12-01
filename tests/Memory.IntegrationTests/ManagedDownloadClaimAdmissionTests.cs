using System.Data;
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

public sealed class ManagedDownloadClaimAdmissionTests(ManagedObjectReclaimWorkerTests.PostgresFixture fixture)
    : IClassFixture<ManagedObjectReclaimWorkerTests.PostgresFixture>
{
    [DockerRequiredFact]
    public async Task Exclusive_claim_winning_while_download_waits_blocks_the_lease_and_receipt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var (objectId, actor, request) = await SeedAsync(ct);
        await using var writer = fixture.Services.CreateAsyncScope();
        await using var holder = fixture.Services.CreateAsyncScope();
        var writerDb = writer.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var holderDb = holder.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var connectionString = fixture.ObserverConnectionString;
        await writerDb.Database.OpenConnectionAsync(ct);
        await holderDb.Database.OpenConnectionAsync(ct);
        await using var transaction = await holderDb.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await ManagedObjectLifecycle.LockAsync(holderDb, objectId, ct);
        await using var barrier = await PostgresAdvisoryLockBarrier.CreateAsync(transaction, holderDb.Database.GetDbConnection(),
            writerDb.Database.GetDbConnection(), connectionString, ct);
        var downloading = CreateTransfer(writerDb, actor).CreateDownloadAsync(request, ct);
        try
        {
            await barrier.WaitForWriterBlockedAsync(ct);
            var now = DateTimeOffset.UtcNow;
            holderDb.ManagedObjectReclaimClaims.Add(new ManagedObjectReclaimClaim
            {
                ManagedObjectId = objectId,
                ClaimId = Guid.NewGuid(),
                Kind = ManagedObjectReclaimKind.FilePrimary,
                EncryptionGeneration = 3,
                CreatedAt = now,
                UpdatedAt = now
            });
            await holderDb.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            await barrier.ReleaseHolderAsync(ct);

            var pending = () => downloading;
            await pending.Should().ThrowAsync<InvalidOperationException>().WithMessage("Managed object is not available for transfer.");
            (await writerDb.ManagedTransferSessions.AnyAsync(session => session.ManagedObjectId == objectId, ct)).Should().BeFalse();
            (await writerDb.ManagedTransferOperationRecords.AnyAsync(operation => operation.RequestId == request.IdempotencyKey, ct))
                .Should().BeFalse();
        }
        finally
        {
            await barrier.ReleaseHolderAsync(CancellationToken.None);
            await Task.WhenAny(downloading, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    }

    [DockerRequiredFact]
    public async Task Unclaimed_lease_and_its_existing_receipt_can_commit_beside_an_independent_shared_reader()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var (objectId, actor, request) = await SeedAsync(ct);
        await using var holder = fixture.Services.CreateAsyncScope();
        await using var writer = fixture.Services.CreateAsyncScope();
        var holderDb = holder.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var writerDb = writer.ServiceProvider.GetRequiredService<MemoryDbContext>();
        Task<ManagedTransferSessionResult>? downloading = null;
        try
        {
            await using var transaction = await holderDb.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await ManagedObjectLifecycle.LockSharedAsync(holderDb, objectId, ct);
            downloading = CreateTransfer(writerDb, actor).CreateDownloadAsync(request, ct);
            var lease = await downloading.WaitAsync(TimeSpan.FromSeconds(10), ct);
            lease.Object.Should().Be(new ManagedObjectRef(objectId, 3));
            lease.Operation.Should().Be(ManagedTransferOperation.Download);
            var saved = await holderDb.ManagedTransferSessions.AsNoTracking().Include(session => session.Operations)
                .SingleAsync(session => session.Id == lease.SessionId, ct);
            saved.OwnerUserId.Should().Be(actor.UserId);
            saved.ManagedObjectId.Should().Be(objectId);
            saved.EncryptionGeneration.Should().Be(3);
            saved.Operations.Should().ContainSingle().Which.RequestId.Should().Be(request.IdempotencyKey);
        }
        finally
        {
            if (downloading is not null)
                await Task.WhenAny(downloading, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    }

    [DockerRequiredTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Range_rechecks_claim_and_capability_expiry_after_waiting_for_the_object(bool claimWins)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var clock = new SettableClock();
        var (objectId, actor, request) = await SeedAsync(ct);
        await using var reader = fixture.Services.CreateAsyncScope();
        await using var holder = fixture.Services.CreateAsyncScope();
        var readerDb = reader.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var holderDb = holder.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var service = CreateTransfer(readerDb, actor, clock);
        var lease = await service.CreateDownloadAsync(request, ct);
        clock.UtcNow = lease.ExpiresAt.AddSeconds(-1);

        var connectionString = fixture.ObserverConnectionString;
        await readerDb.Database.OpenConnectionAsync(ct);
        await holderDb.Database.OpenConnectionAsync(ct);
        await using var transaction = await holderDb.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await ManagedObjectLifecycle.LockAsync(holderDb, objectId, ct);
        await using var barrier = await PostgresAdvisoryLockBarrier.CreateAsync(transaction, holderDb.Database.GetDbConnection(),
            readerDb.Database.GetDbConnection(), connectionString, ct);
        await using var output = new MemoryStream();
        var copying = service.CopyRangeAsync(new(lease.SessionId, lease.Capability, lease.Revision, "synthetic-range", 0, 1), output, ct);
        try
        {
            await barrier.WaitForWriterBlockedAsync(ct);
            if (claimWins)
            {
                holderDb.ManagedObjectReclaimClaims.Add(new ManagedObjectReclaimClaim
                {
                    ManagedObjectId = objectId,
                    ClaimId = Guid.NewGuid(),
                    Kind = ManagedObjectReclaimKind.FilePrimary,
                    EncryptionGeneration = lease.Object.Generation,
                    CreatedAt = clock.UtcNow,
                    UpdatedAt = clock.UtcNow
                });
                await holderDb.SaveChangesAsync(ct);
            }
            else
            {
                clock.UtcNow = lease.ExpiresAt;
            }
            await transaction.CommitAsync(ct);
            await barrier.ReleaseHolderAsync(ct);

            if (claimWins)
            {
                await FluentActions.Awaiting(() => copying).Should().ThrowAsync<InvalidOperationException>()
                    .WithMessage("Managed object is not available for transfer.");
            }
            else
            {
                await FluentActions.Awaiting(() => copying).Should().ThrowAsync<UnauthorizedAccessException>()
                    .WithMessage("Transfer capability is not active.");
            }
            output.Length.Should().Be(0);
            var saved = await holderDb.ManagedTransferSessions.AsNoTracking().Include(session => session.Operations)
                .SingleAsync(session => session.Id == lease.SessionId, ct);
            saved.Revision.Should().Be(lease.Revision);
            saved.UsedBytes.Should().Be(0);
            saved.Operations.Should().ContainSingle().Which.RequestId.Should().Be(request.IdempotencyKey);
        }
        finally
        {
            await barrier.ReleaseHolderAsync(CancellationToken.None);
            await Task.WhenAny(copying, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    }

    private async Task<(Guid ObjectId, ContextHubRequestActor Actor, CreateManagedDownloadRequest Request)> SeedAsync(CancellationToken ct)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var seedOwner = new Guid("73000000-0000-0000-0000-000000000001");
        var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Id == seedOwner, ct);
        var now = DateTimeOffset.UtcNow;
        var project = $"synthetic-download-{Guid.NewGuid():N}";
        var stored = new ManagedObject
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            StorageId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            State = ManagedObjectState.Ready,
            PlaintextLength = 1,
            ChunkSize = 65536,
            ChunkCount = 1,
            EncryptionGeneration = 3,
            KeyId = "synthetic",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            StagedUntil = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ManagedObjects.Add(stored);
        await db.SaveChangesAsync(ct);
        var actor = new ContextHubRequestActor(owner.TenantId, owner.Id, owner.Username, TenantUserRole.Member,
            [SecurityScopes.MemoryRead], [project], IsAuthenticated: true);
        return (stored.Id, actor, new CreateManagedDownloadRequest(project, stored.Id, "synthetic review", Guid.NewGuid().ToString("N")));
    }

    private static ManagedTransferService CreateTransfer(MemoryDbContext db, ContextHubRequestActor actor, IClock? clock = null)
        => new(db, new RequestActorAccessor { Current = actor }, clock ?? new TestClock(), null!, null!, null!,
            Options.Create(new ManagedTransferOptions()));

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed class SettableClock : IClock
    {
        private long utcTicks = DateTimeOffset.UtcNow.UtcTicks;

        public DateTimeOffset UtcNow
        {
            get => new(Interlocked.Read(ref utcTicks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref utcTicks, value.UtcTicks);
        }
    }
}
