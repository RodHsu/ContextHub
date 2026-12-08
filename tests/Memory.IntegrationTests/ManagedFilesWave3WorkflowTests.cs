using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class ManagedFilesWave3WorkflowTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    private static ReadOnlySpan<byte> QuarantineFixtureContent => "inert quarantine review fixture"u8;

    [DockerRequiredFact]
    public async Task File_registration_falls_back_to_the_verified_upload_after_a_claim_commits_while_waiting()
    {
        using var runLimit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = runLimit.Token;
        var factory = environment.GetFactory();
        using var writer = factory.Services.CreateScope();
        UseBootstrapActor(writer.ServiceProvider);
        var db = writer.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var files = writer.ServiceProvider.GetRequiredService<IManagedFileService>();
        var root = Path.Combine(AppContext.BaseDirectory, "managed-claim-fixtures", Guid.NewGuid().ToString("N"));
        var transfer = CreateTransfer(writer.ServiceProvider, db, root);
        var project = $"claim-attachment-{Guid.NewGuid():N}";
        var payload = "synthetic payload for the verified upload"u8.ToArray();
        try
        {
            var sourceId = await UploadAsync(transfer, project, payload, "source");
            var source = await files.CreateAsync(new(sourceId, "source.txt", "text/plain", "review", "source-file", project), ct);
            source.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
            var uploadId = await UploadAsync(transfer, project, payload, "fallback");
            var request = new CreateManagedFileRequest(uploadId, "fallback.txt", "text/plain", "review", "fallback-file",
                project, ManagedFileCreateIntent.CreateSeparateLogicalFile, SemanticPurposeConfirmed: true);

            using var holder = factory.Services.CreateScope();
            var holderDb = holder.ServiceProvider.GetRequiredService<MemoryDbContext>();
            await db.Database.OpenConnectionAsync(ct);
            await holderDb.Database.OpenConnectionAsync(ct);
            await using var transaction = await holderDb.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await holderDb.AcquireTransactionLockAsync($"managed-object-lifecycle:{sourceId:D}", ct);
            await using var barrier = await PostgresAdvisoryLockBarrier.CreateAsync(transaction, holderDb.Database.GetDbConnection(),
                db.Database.GetDbConnection(), environment.PostgresConnectionString!, ct);
            var register = files.CreateAsync(request, ct);
            try
            {
                await barrier.WaitForWriterBlockedAsync(ct);
                holderDb.ManagedObjectReclaimClaims.Add(TestClaim(sourceId, ManagedObjectReclaimKind.FilePrimary));
                await holderDb.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                await barrier.ReleaseHolderAsync(ct);
                var result = await register;
                result.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
                result.BinaryReused.Should().BeFalse();
                result.CandidateFileIds.Should().BeEmpty();
                (await db.FileVersions.AsNoTracking().SingleAsync(row => row.Id == result.FileVersionId, ct))
                    .ManagedObjectId.Should().Be(uploadId);
                (await db.ManagedObjects.AsNoTracking().SingleAsync(row => row.Id == uploadId, ct))
                    .State.Should().Be(ManagedObjectState.Ready);
                var replay = await files.CreateAsync(request, ct);
                replay.FileVersionId.Should().Be(result.FileVersionId);
                var attachClaimedUpload = () => files.CreateAsync(request with { ManagedObjectId = sourceId, IdempotencyKey = "new-receipt", FileName = "third.txt" }, ct);
                await attachClaimedUpload.Should().ThrowAsync<InvalidOperationException>().WithMessage("*integrity verified and ready*");
            }
            finally
            {
                await barrier.ReleaseHolderAsync(CancellationToken.None);
                await Task.WhenAny(register, Task.Delay(TimeSpan.FromSeconds(10)));
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Reclaim_claims_block_representation_and_upload_mutations_while_completed_receipts_still_replay()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var root = Path.Combine(AppContext.BaseDirectory, "managed-claim-fixtures", Guid.NewGuid().ToString("N"));
        var transfer = CreateTransfer(scope.ServiceProvider, db, root);
        var files = scope.ServiceProvider.GetRequiredService<IManagedFileService>();
        var project = $"claim-transfer-{Guid.NewGuid():N}";
        var payload = "benign transfer fixture"u8.ToArray();
        var hash = Hash(payload);
        var ct = CancellationToken.None;
        try
        {
            var original = await UploadAsync(transfer, project, "ordinary source fixture"u8.ToArray(), "logical-source");
            var registered = await files.CreateAsync(new(original, "approved-source.txt", "text/plain", "review", "ready-source", project), ct);
            var version = registered.FileVersionId!.Value;
            await files.ApplySecurityAssessmentAsync(version, new(true, true, "fixture-scanner", "fixture-policy", []), ct);

            var completed = await transfer.CreateUploadAsync(new(project, payload.Length, "review", "completed-fixture"), ct);
            var completeChunk = new ManagedChunkWriteRequest(completed.SessionId, completed.Capability, completed.Revision,
                "complete-chunk", 0, payload.ToArray(), hash);
            var acceptedChunk = await transfer.UploadChunkAsync(completeChunk, ct);
            var acceptedComplete = await transfer.CompleteUploadAsync(completed.SessionId, completed.Capability, acceptedChunk.Revision, "complete-upload", ct);
            var usableObject = await UploadAsync(transfer, project, payload, "usable-artifact");
            var representation = new CreateFileRepresentationRequest(version, FileRepresentationKind.Preview, hash,
                FileClassification.Normal, usableObject);
            (await files.AddRepresentationAsync(representation, ct)).ManagedObjectId.Should().Be(usableObject);
            (await files.AddRepresentationAsync(representation with { ManagedObjectId = null }, ct)).ManagedObjectId.Should().BeNull();

            var incomplete = await transfer.CreateUploadAsync(new(project, payload.Length, "review", "incomplete-fixture"), ct);
            var staged = await transfer.CreateUploadAsync(new(project, payload.Length, "review", "staged-fixture"), ct);
            var received = await transfer.UploadChunkAsync(
                new(staged.SessionId, staged.Capability, staged.Revision, "staged-chunk", 0, payload.ToArray(), hash), ct);
            using (var claims = environment.GetFactory().Services.CreateScope())
            {
                var claimsDb = claims.ServiceProvider.GetRequiredService<MemoryDbContext>();
                claimsDb.ManagedObjectReclaimClaims.AddRange(
                    TestClaim(completed.Object.ObjectId, ManagedObjectReclaimKind.FilePrimary),
                    TestClaim(incomplete.Object.ObjectId, ManagedObjectReclaimKind.StagedExpiry),
                    TestClaim(staged.Object.ObjectId, ManagedObjectReclaimKind.StagedExpiry));
                await claimsDb.SaveChangesAsync(ct);
            }

            var claimedRepresentation = () => files.AddRepresentationAsync(representation with { ManagedObjectId = completed.Object.ObjectId }, ct);
            await claimedRepresentation.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*not available*");
            var deniedWrite = () => transfer.UploadChunkAsync(new(incomplete.SessionId, incomplete.Capability,
                incomplete.Revision, "blocked-chunk", 0, payload.ToArray(), hash), ct);
            await deniedWrite.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*not active*");
            var deniedComplete = () => transfer.CompleteUploadAsync(staged.SessionId, staged.Capability, received.Revision, "blocked-complete", ct);
            await deniedComplete.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*not active*");
            (await transfer.UploadChunkAsync(completeChunk with { Plaintext = payload.ToArray() }, ct))
                .Should().Be(acceptedChunk with { Replayed = true });
            (await transfer.CompleteUploadAsync(completed.SessionId, completed.Capability, acceptedChunk.Revision, "complete-upload", ct))
                .Should().Be(acceptedComplete with { Replayed = true });
            (await db.ManagedObjectChunks.AsNoTracking().CountAsync(row => row.ManagedObjectId == incomplete.Object.ObjectId, ct)).Should().Be(0);
            (await db.ManagedObjects.AsNoTracking().SingleAsync(row => row.Id == staged.Object.ObjectId, ct)).State.Should().Be(ManagedObjectState.Staged);
            (await db.ManagedTransferOperationRecords.AsNoTracking().CountAsync(row => row.SessionId == completed.SessionId, ct)).Should().Be(3);
            (await db.FileRepresentations.AsNoTracking().CountAsync(row => row.FileVersionId == version, ct)).Should().Be(2);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static ManagedObjectReclaimClaim TestClaim(Guid objectId, ManagedObjectReclaimKind kind)
    {
        var now = DateTimeOffset.UtcNow;
        return new ManagedObjectReclaimClaim
        {
            ManagedObjectId = objectId,
            ClaimId = Guid.NewGuid(),
            Kind = kind,
            EncryptionGeneration = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    [DockerRequiredFact]
    public async Task Logical_delete_rechecks_holds_and_claims_after_waiting_for_a_representation_object()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var objectStore = new NoPhysicalDeleteStore();
        await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IManagedObjectStore>();
            services.AddSingleton<IManagedObjectStore>(objectStore);
        }));
        var project = $"delete-representation-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var files = new List<FileAsset>();
        Guid derivedObjectId;
        ContextHubRequestActor caller;
        ContextHubRequestActor other;
        using (var setup = factory.Services.CreateScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            caller = UseBootstrapActor(setup.ServiceProvider) with { Role = TenantUserRole.Member, Scopes = [SecurityScopes.MemoryWrite] };
            var userName = $"synthetic-delete-{Guid.NewGuid():N}";
            var differentOwner = new TenantUser
            {
                TenantId = caller.TenantId!.Value,
                Username = userName,
                DisplayName = "Synthetic file owner",
                Email = userName + "@example.test",
                PasswordHash = "synthetic",
                Role = TenantUserRole.Member,
                Status = TenantUserStatus.Active,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.TenantUsers.Add(differentOwner);
            await db.SaveChangesAsync(ct);
            other = caller with { UserId = differentOwner.Id, Username = differentOwner.Username };

            ManagedObject NewObject(string identity) => new()
            {
                TenantId = caller.TenantId,
                OwnerUserId = caller.UserId,
                ProjectId = project,
                State = ManagedObjectState.Ready,
                StorageId = Hash(project + identity),
                PlaintextSha256 = Hash(identity),
                PlaintextLength = identity.Length,
                ChunkSize = 65536,
                ChunkCount = 1,
                KeyId = "synthetic",
                WrappedDek = new byte[32],
                WrapNonce = new byte[12],
                WrapTag = new byte[16],
                StagedUntil = now,
                CreatedAt = now,
                UpdatedAt = now
            };
            var primary = NewObject("primary");
            var derived = NewObject("representation");
            derivedObjectId = derived.Id;
            db.ManagedObjects.AddRange(primary, derived);
            await db.SaveChangesAsync(ct);
            foreach (var (name, owner) in new[] { ("held.txt", caller), ("unheld.txt", caller), ("other.txt", other) })
            {
                var asset = new FileAsset
                {
                    TenantId = owner.TenantId,
                    OwnerUserId = owner.UserId,
                    ProjectId = project,
                    LogicalFileName = name,
                    NormalizedFileName = name,
                    State = FileAssetState.Active,
                    CreatedByActorId = owner.UserId!.Value.ToString("D"),
                    CreatedAt = now,
                    UpdatedAt = now
                };
                var version = new FileVersion
                {
                    FileAssetId = asset.Id,
                    ManagedObjectId = primary.Id,
                    VersionNumber = 1,
                    ContentSha256 = primary.PlaintextSha256!,
                    DeduplicationScopeKey = Hash(project + name),
                    Lifecycle = FileVersionLifecycle.Ready,
                    Classification = FileClassification.Normal,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.FileAssets.Add(asset);
                db.FileVersions.Add(version);
                files.Add(asset);
                if (owner.UserId == caller.UserId)
                {
                    db.FileRepresentations.Add(new FileRepresentation
                    {
                        FileVersionId = version.Id,
                        ManagedObjectId = derivedObjectId,
                        Kind = FileRepresentationKind.Preview,
                        Classification = FileClassification.Normal,
                        SourceClassificationRevision = 1,
                        ContentHash = derived.PlaintextSha256!,
                        CreatedAt = now
                    });
                }
            }
            await db.SaveChangesAsync(ct);
        }

        using var writer = factory.Services.CreateScope();
        using var holder = factory.Services.CreateScope();
        var writerDb = writer.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var holderDb = holder.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var accessor = writer.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var service = writer.ServiceProvider.GetRequiredService<IManagedFileService>();
        var held = files[0];
        var unheld = files[1];
        var foreign = files[2];
        var request = new FileDeleteRequest(held.Id, "synthetic retention review", "held-request");
        accessor.Current = other;
        var crossOwner = () => service.RequestDeleteAsync(request, ct);
        await crossOwner.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("File is not available.");
        accessor.Current = caller;
        await writerDb.Database.OpenConnectionAsync(ct);
        await holderDb.Database.OpenConnectionAsync(ct);
        (await writerDb.FileAssets.Include(x => x.Relations).SingleAsync(x => x.Id == held.Id, ct)).Relations.Should().BeEmpty();
        await using var lockTransaction = await holderDb.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await ManagedObjectLifecycle.LockAsync(holderDb, derivedObjectId, ct);
        await using var barrier = await PostgresAdvisoryLockBarrier.CreateAsync(lockTransaction, holderDb.Database.GetDbConnection(),
            writerDb.Database.GetDbConnection(), environment.PostgresConnectionString!, ct);
        var deleting = service.RequestDeleteAsync(request, ct);
        try
        {
            await barrier.WaitForWriterBlockedAsync(ct);
            holderDb.FileRelations.Add(new FileRelation
            {
                FileAssetId = held.Id,
                Kind = FileRelationKind.SecurityHold,
                TargetProjectId = project,
                TargetId = "synthetic-representation-retention",
                Purpose = "synthetic retention",
                CreatedAt = now
            });
            await holderDb.SaveChangesAsync(ct);
            await lockTransaction.CommitAsync(ct);
            await barrier.ReleaseHolderAsync(ct);
            var result = await deleting;
            result.RequiresUserDecision.Should().BeTrue();
            result.Records.Should().ContainSingle().Which.LegalHold.Should().BeTrue();

            await using (var claimTransaction = await holderDb.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
            {
                await ManagedObjectLifecycle.LockAsync(holderDb, derivedObjectId, ct);
                holderDb.ManagedObjectReclaimClaims.Add(TestClaim(derivedObjectId, ManagedObjectReclaimKind.FilePrimary));
                await holderDb.SaveChangesAsync(ct);
                await claimTransaction.CommitAsync(ct);
            }
            var replay = await service.RequestDeleteAsync(request, ct);
            replay.Records.Should().ContainSingle().Which.Id.Should().Be(result.Records.Single().Id);
            var conflicts = () => service.RequestDeleteAsync(new(unheld.Id, "synthetic claim conflict", "unheld-request"), ct);
            await conflicts.Should().ThrowAsync<DbUpdateConcurrencyException>().WithMessage("The file changed before deletion could be recorded.");
            (await writerDb.FileAssets.AsNoTracking().SingleAsync(x => x.Id == unheld.Id, ct)).State.Should().Be(FileAssetState.Active);
            (await writerDb.FileAssets.AsNoTracking().SingleAsync(x => x.Id == foreign.Id, ct)).State.Should().Be(FileAssetState.Active);
            (await writerDb.FileDeletionRecords.CountAsync(x => x.FileAssetId == foreign.Id || x.FileAssetId == unheld.Id, ct)).Should().Be(0);
            objectStore.DeleteCalls.Should().Be(0);
        }
        finally
        {
            await barrier.ReleaseHolderAsync(CancellationToken.None);
            await Task.WhenAny(deleting, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    }

    private sealed class NoPhysicalDeleteStore : IManagedObjectStore
    {
        public int DeleteCalls { get; private set; }

        public Task DeleteObjectAsync(string storageId, CancellationToken cancellationToken)
        {
            DeleteCalls++;
            throw new InvalidOperationException("The synthetic logical-delete fixture cannot physically delete objects.");
        }

        public Task PutChunkAsync(string storageId, int chunkIndex, ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<int> ReadChunkAsync(string storageId, int chunkIndex, Memory<byte> destination, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<bool> ChunkExistsAsync(string storageId, int chunkIndex, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    [DockerRequiredFact]
    public async Task Logical_delete_observes_a_hold_committed_while_waiting_for_the_asset_lock()
    {
        var factory = environment.GetFactory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var now = DateTimeOffset.UtcNow;
        var project = $"delete-hold-{Guid.NewGuid():N}";
        Guid fileId;
        Guid versionId;
        Guid unheldFileId;
        Guid unheldVersionId;
        Guid objectId;
        using (var setup = factory.Services.CreateScope())
        {
            var actor = UseBootstrapActor(setup.ServiceProvider);
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var managedObject = new ManagedObject
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = project,
                State = ManagedObjectState.Ready,
                StorageId = Hash(project),
                PlaintextSha256 = Hash("synthetic"),
                PlaintextLength = 9,
                ChunkSize = 65536,
                ChunkCount = 1,
                KeyId = "fixture",
                WrappedDek = new byte[32],
                WrapNonce = new byte[12],
                WrapTag = new byte[16],
                StagedUntil = now.AddMinutes(10),
                CreatedAt = now,
                UpdatedAt = now
            };
            FileAsset CreateAsset(string name) => new()
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = project,
                LogicalFileName = name,
                NormalizedFileName = name,
                State = FileAssetState.Active,
                CreatedByActorId = actor.UserId!.Value.ToString("D"),
                CreatedAt = now,
                UpdatedAt = now
            };
            var asset = CreateAsset("synthetic-held.txt");
            var unheldAsset = CreateAsset("synthetic-unheld.txt");
            db.ManagedObjects.Add(managedObject);
            db.FileAssets.AddRange(asset, unheldAsset);
            await db.SaveChangesAsync(ct);
            FileVersion CreateVersion(FileAsset owner) => new()
            {
                FileAssetId = owner.Id,
                ManagedObjectId = managedObject.Id,
                VersionNumber = 1,
                ContentSha256 = managedObject.PlaintextSha256!,
                DeduplicationScopeKey = Hash($"{project}/{owner.Id:D}"),
                ContentType = "text/plain",
                Classification = FileClassification.Normal,
                Lifecycle = FileVersionLifecycle.Ready,
                SearchProjectionAllowed = true,
                EmbeddingAllowed = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            var version = CreateVersion(asset);
            var unheldVersion = CreateVersion(unheldAsset);
            db.FileVersions.AddRange(version, unheldVersion);
            await db.SaveChangesAsync(ct);
            fileId = asset.Id;
            versionId = version.Id;
            unheldFileId = unheldAsset.Id;
            unheldVersionId = unheldVersion.Id;
            objectId = managedObject.Id;
        }

        using var writer = factory.Services.CreateScope();
        UseBootstrapActor(writer.ServiceProvider);
        var writerDb = writer.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var service = writer.ServiceProvider.GetRequiredService<IManagedFileService>();
        using var holder = factory.Services.CreateScope();
        var holderDb = holder.ServiceProvider.GetRequiredService<MemoryDbContext>();
        await writerDb.Database.OpenConnectionAsync(ct);
        await holderDb.Database.OpenConnectionAsync(ct);
        var stale = await writerDb.FileAssets.Include(asset => asset.Versions).Include(asset => asset.Relations)
            .SingleAsync(asset => asset.Id == fileId, ct);
        stale.Relations.Should().BeEmpty();
        await using var transaction = await holderDb.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await holderDb.AcquireTransactionLockAsync($"managed-file-delete:{fileId:D}", ct);
        await using var barrier = await PostgresAdvisoryLockBarrier.CreateAsync(transaction, holderDb.Database.GetDbConnection(),
            writerDb.Database.GetDbConnection(), environment.PostgresConnectionString!, ct);
        var request = new FileDeleteRequest(fileId, "synthetic deletion review", "wait-for-hold");
        var deletion = service.RequestDeleteAsync(request, ct);
        try
        {
            await barrier.WaitForWriterBlockedAsync(ct);
            holderDb.FileRelations.Add(new FileRelation
            {
                FileAssetId = fileId,
                Kind = FileRelationKind.LegalHold,
                TargetProjectId = project,
                TargetId = "synthetic-legal-hold",
                Purpose = "synthetic retention",
                CreatedAt = now
            });
            await holderDb.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            await barrier.ReleaseHolderAsync(ct);
            var result = await deletion;
            result.RequiresUserDecision.Should().BeTrue();
            result.State.Should().Be(FileDeletionState.DeleteRequested);
            var record = result.Records.Should().ContainSingle().Which;
            record.LegalHold.Should().BeTrue();
            var replay = await service.RequestDeleteAsync(request, ct);
            replay.Records.Should().ContainSingle().Which.Id.Should().Be(record.Id);
            (await writerDb.FileDeletionRecords.CountAsync(row => row.FileAssetId == fileId, ct)).Should().Be(1);
            (await writerDb.FileAssets.AsNoTracking().SingleAsync(asset => asset.Id == fileId, ct)).State.Should().Be(FileAssetState.Active);
            var persistedVersion = await writerDb.FileVersions.AsNoTracking().SingleAsync(version => version.Id == versionId, ct);
            persistedVersion.Lifecycle.Should().Be(FileVersionLifecycle.Ready);
            persistedVersion.SearchProjectionAllowed.Should().BeTrue();

            var permitted = await service.RequestDeleteAsync(new(unheldFileId, "synthetic unheld review", "ordinary-delete"), ct);
            permitted.RequiresUserDecision.Should().BeFalse();
            permitted.State.Should().Be(FileDeletionState.PhysicalDeletePending);
            permitted.Records.Should().ContainSingle().Which.ManagedObjectId.Should().Be(objectId);
            (await writerDb.FileAssets.AsNoTracking().SingleAsync(asset => asset.Id == unheldFileId, ct)).State.Should().Be(FileAssetState.LogicalDeleted);
            var deletedVersion = await writerDb.FileVersions.AsNoTracking().SingleAsync(version => version.Id == unheldVersionId, ct);
            deletedVersion.Lifecycle.Should().Be(FileVersionLifecycle.LogicalDeleted);
            deletedVersion.SearchProjectionAllowed.Should().BeFalse();
            (await writerDb.ManagedObjects.AsNoTracking().SingleAsync(item => item.Id == objectId, ct)).State.Should().Be(ManagedObjectState.Ready);
        }
        finally
        {
            await barrier.ReleaseHolderAsync();
            if (!deletion.IsCompleted) await deletion.WaitAsync(ct);
        }
    }

    [DockerRequiredFact]
    public async Task File_readiness_gates_content_operations_and_representations_preserving_metadata_and_audit()
    {
        var factory = environment.GetFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var actor = UseBootstrapActor(services);
        var actors = services.GetRequiredService<IRequestActorAccessor>();
        var db = services.GetRequiredService<MemoryDbContext>();
        var files = services.GetRequiredService<IManagedFileService>();
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        var root = Path.Combine(Path.GetTempPath(), "contexthub-file-readiness", Guid.NewGuid().ToString("N"));
        var project = $"file-readiness-{Guid.NewGuid():N}";
        var operations = new[]
        {
            FileOperation.Read, FileOperation.Download, FileOperation.Extract, FileOperation.Ocr,
            FileOperation.Embed, FileOperation.SearchIndex, FileOperation.AutoShare, FileOperation.CrossProjectShare
        };

        try
        {
            var transfer = CreateTransfer(services, db, root);
            var objectId = await UploadAsync(transfer, project, "synthetic readiness fixture"u8.ToArray(), "readiness");
            var created = await files.CreateAsync(new(objectId, "readiness.txt", "text/plain", "readiness", "file", project,
                ManagedFileCreateIntent.CreateNewFile), CancellationToken.None);
            var versionId = created.FileVersionId!.Value;
            var fileId = created.FileId!.Value;
            foreach (var operation in operations.Append(FileOperation.Metadata))
            {
                await foundation.UpsertExplicitGrantAsync(new(null, project, actor.UserId!.Value.ToString("D"),
                    operation.ToString().ToLowerInvariant(), AuthorizationEffect.Allow, "readiness-fixture", 0,
                    "File", fileId.ToString("D")), CancellationToken.None);
            }

            using var client = factory.CreateClient();
            var authorizePath = $"/api/files/{versionId:D}/authorize";
            var representationPath = $"/api/files/{versionId:D}/representations";
            var pending = await DecideAsync(FileOperation.Read, "pending");
            pending.Allowed.Should().BeFalse();
            pending.ReasonCode.Should().Be("SecurityScanRequired");
            (await DecideAsync(FileOperation.Embed, "pending")).ReasonCode.Should().Be("RestrictedProjectionDenied");
            (await DecideAsync(FileOperation.Metadata, "pending-metadata")).Allowed.Should().BeTrue();
            using var pendingWrite = await client.PostAsJsonAsync(representationPath,
                new { Kind = FileRepresentationKind.Preview, ContentHash = Hash("pending"), Classification = FileClassification.Restricted });
            pendingWrite.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            foreach (var unauthorized in new[]
                     {
                         actor with { AllowedProjectIds = [$"{project}-other"] },
                         actor with { Role = TenantUserRole.Member, UserId = Guid.NewGuid(), Scopes = [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite] },
                         actor with { TenantId = Guid.NewGuid() }
                     })
            {
                actors.Current = unauthorized;
                var unauthorizedDecision = () => files.AuthorizeOperationAsync(versionId, FileOperation.Metadata, "out-of-scope", CancellationToken.None);
                var unauthorizedWrite = () => files.AddRepresentationAsync(new(versionId, FileRepresentationKind.Preview,
                    Hash("out-of-scope"), FileClassification.Restricted), CancellationToken.None);
                await unauthorizedDecision.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("File version is not available.");
                await unauthorizedWrite.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("File version is not available.");
            }
            actors.Current = actor;

            var assessed = await files.ApplySecurityAssessmentAsync(versionId,
                new FileSecurityAssessment(true, true, "fixture-scanner", "fixture-policy", []), CancellationToken.None);
            assessed.Lifecycle.Should().Be(FileVersionLifecycle.Ready);
            foreach (var operation in operations)
                (await DecideAsync(operation, "fresh")).Allowed.Should().BeTrue();
            using var readyWrite = await client.PostAsJsonAsync(representationPath,
                new { Kind = FileRepresentationKind.Preview, ContentHash = Hash("fresh"), Classification = FileClassification.Normal });
            readyWrite.StatusCode.Should().Be(HttpStatusCode.OK);

            (await files.SearchAsync(project, "readiness.txt", 10, CancellationToken.None))
                .Should().ContainSingle().Which.FileVersionId.Should().Be(versionId);
            await db.FileVersions.Where(version => version.Id == versionId).ExecuteUpdateAsync(set => set.SetProperty(version => version.NeedsRescan, true));
            (await files.SearchAsync(project, "readiness.txt", 10, CancellationToken.None)).Should().BeEmpty();

            using var reconciliation = factory.Services.CreateScope();
            var reconciler = reconciliation.ServiceProvider.GetRequiredService<IManagedFileProjectionReconciler>();
            await reconciler.RunAsync(CancellationToken.None);
            var projection = await db.FileSearchProjections.AsNoTracking().SingleAsync(row => row.FileVersionId == versionId);
            projection.ClassificationRevision.Should().Be(assessed.ClassificationRevision);
            projection.ContentSearchEnabled.Should().BeFalse();
            projection.EmbeddingEnabled.Should().BeFalse();
            projection.InvalidatedAt.Should().NotBeNull();
            (await reconciler.RunAsync(CancellationToken.None)).Should().Be(new ManagedFileProjectionReconciliationResult(0, 0, 0));
            foreach (var operation in operations)
            {
                var stale = await DecideAsync(operation, "rescan-required");
                stale.Allowed.Should().BeFalse();
                stale.ReasonCode.Should().Be("SecurityScanRequired");
            }
            (await DecideAsync(FileOperation.Metadata, "stale-metadata")).Allowed.Should().BeTrue();
            // This service scope still tracks the formerly fresh source. A new derived write must read the current state.
            var staleWrite = () => files.AddRepresentationAsync(new(versionId, FileRepresentationKind.SearchProjection,
                Hash("stale"), FileClassification.Normal), CancellationToken.None);
            await staleWrite.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("File content requires a completed security scan.");

            var retained = await db.FileRepresentations.AsNoTracking().SingleAsync(row => row.FileVersionId == versionId);
            retained.SourceClassificationRevision.Should().Be(assessed.ClassificationRevision);
            retained.ContentHash.Should().Be(Hash("fresh"));
            var events = await db.FileAccessEvents.AsNoTracking().Where(row => row.FileVersionId == versionId).ToArrayAsync();
            events.Should().NotContain(row => row.Purpose == "out-of-scope");
            events.Should().ContainSingle(row => row.Purpose == "pending" && row.Operation == FileOperation.Read && !row.Allowed &&
                row.ReasonCode == "SecurityScanRequired");
            var blocked = events.Where(row => row.Purpose == "rescan-required").ToArray();
            blocked.Select(row => row.Operation).Should().BeEquivalentTo(operations);
            blocked.Should().OnlyContain(row => !row.Allowed && row.ReasonCode == "SecurityScanRequired");

            await db.FileSearchProjections.Where(row => row.FileVersionId == versionId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.RedactedText, "untrusted-invalidated-text"));
            await db.FileVersions.Where(version => version.Id == versionId)
                .ExecuteUpdateAsync(update => update.SetProperty(version => version.NeedsRescan, false));
            (await reconciler.RunAsync(CancellationToken.None)).Should().Be(new ManagedFileProjectionReconciliationResult(1, 0, 0));
            var rebuilt = await db.FileSearchProjections.AsNoTracking().SingleAsync(row => row.FileVersionId == versionId);
            rebuilt.ContentSearchEnabled.Should().BeTrue();
            rebuilt.EmbeddingEnabled.Should().BeTrue();
            rebuilt.InvalidatedAt.Should().BeNull();
            rebuilt.RedactedText.Should().BeEmpty();
            (await files.SearchAsync(project, "readiness.txt", 10, CancellationToken.None)).Should().ContainSingle();
            (await files.SearchAsync(project, "untrusted-invalidated-text", 10, CancellationToken.None)).Should().BeEmpty();

            async Task<FileOperationDecision> DecideAsync(FileOperation operation, string purpose)
            {
                using var response = await client.PostAsJsonAsync(authorizePath, new { Operation = operation, Purpose = purpose });
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                return (await response.Content.ReadFromJsonAsync<FileOperationDecision>())!;
            }
        }
        finally
        {
            actors.Current = actor;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Projection_reconciliation_defers_locked_file_and_rechecks_retirement_on_next_run()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var factory = environment.GetFactory();
        using var holder = factory.Services.CreateScope();
        using var worker = factory.Services.CreateScope();
        var services = holder.ServiceProvider;
        UseBootstrapActor(services);
        var holderDb = services.GetRequiredService<MemoryDbContext>();
        var workerDb = worker.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var files = services.GetRequiredService<IManagedFileService>();
        var reconciler = worker.ServiceProvider.GetRequiredService<IManagedFileProjectionReconciler>();
        var root = Path.Combine(Path.GetTempPath(), "contexthub-file-projection", Guid.NewGuid().ToString("N"));
        var project = $"file-projection-{Guid.NewGuid():N}";
        try
        {
            var transfer = CreateTransfer(services, holderDb, root);
            var objectId = await UploadAsync(transfer, project, "synthetic projection fixture"u8.ToArray(), "projection");
            var created = await files.CreateAsync(new(objectId, "projection.txt", "text/plain", "projection", "file", project,
                ManagedFileCreateIntent.CreateNewFile), ct);
            var versionId = created.FileVersionId!.Value;
            var ready = await files.ApplySecurityAssessmentAsync(versionId, new(true, true, "scanner", "policy", []), ct);
            var now = DateTimeOffset.UtcNow;
            await holderDb.FileSearchProjections.Where(row => row.FileVersionId == versionId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(row => row.ClassificationRevision, ready.ClassificationRevision - 1)
                    .SetProperty(row => row.ContentSearchEnabled, false)
                    .SetProperty(row => row.EmbeddingEnabled, false)
                    .SetProperty(row => row.RedactedText, "synthetic pre-retirement text")
                    .SetProperty(row => row.InvalidatedAt, now), ct);
            holderDb.ChangeTracker.Clear();

            await using (var transaction = await holderDb.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
            {
                await holderDb.AcquireTransactionLockAsync($"file-security:{versionId}", ct);
                (await reconciler.RunAsync(ct)).Should().Be(new ManagedFileProjectionReconciliationResult(0, 1, 0));
                var deferred = await workerDb.FileSearchProjections.AsNoTracking().SingleAsync(row => row.FileVersionId == versionId, ct);
                deferred.ClassificationRevision.Should().Be(ready.ClassificationRevision - 1);
                deferred.RedactedText.Should().Be("synthetic pre-retirement text");

                var deletion = await files.RequestDeleteAsync(new(created.FileId!.Value, "synthetic retirement", "projection-race"), ct);
                deletion.State.Should().Be(FileDeletionState.PhysicalDeletePending);
                await transaction.CommitAsync(ct);
            }

            (await reconciler.RunAsync(ct)).Should().Be(new ManagedFileProjectionReconciliationResult(1, 0, 0));
            var repaired = await workerDb.FileSearchProjections.AsNoTracking().SingleAsync(row => row.FileVersionId == versionId, ct);
            repaired.ClassificationRevision.Should().Be(ready.ClassificationRevision);
            repaired.ContentSearchEnabled.Should().BeFalse();
            repaired.EmbeddingEnabled.Should().BeFalse();
            repaired.RedactedText.Should().BeEmpty();
            repaired.InvalidatedAt.Should().NotBeNull();
            (await reconciler.RunAsync(ct)).Should().Be(new ManagedFileProjectionReconciliationResult(0, 0, 0));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Projection_reconciliation_repairs_later_pages_despite_a_lock_and_one_failed_write()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        const int versionCount = 67;
        var factory = environment.GetFactory();
        using var holder = factory.Services.CreateScope();
        using var worker = factory.Services.CreateScope();
        var services = holder.ServiceProvider;
        var actor = UseBootstrapActor(services);
        var db = services.GetRequiredService<MemoryDbContext>();
        var source = services.GetRequiredService<NpgsqlDataSource>();
        var reconciler = worker.ServiceProvider.GetRequiredService<IManagedFileProjectionReconciler>();
        var now = DateTimeOffset.UtcNow;
        var prefix = Guid.NewGuid().ToString("N");
        var project = $"projection-backlog-{prefix}";
        var contentHash = Hash(project);
        var asset = new FileAsset
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = project,
            LogicalFileName = "backlog.txt",
            NormalizedFileName = "backlog.txt",
            State = FileAssetState.Active,
            CreatedByActorId = actor.UserId!.Value.ToString("D"),
            CreatedAt = now,
            UpdatedAt = now
        };
        var managedObject = new ManagedObject
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = project,
            StorageId = contentHash,
            State = ManagedObjectState.Ready,
            PlaintextSha256 = contentHash,
            PlaintextLength = 1,
            ChunkSize = 64 * 1024,
            ChunkCount = 1,
            KeyId = "projection-backlog-fixture",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            StagedUntil = now.AddHours(1),
            CreatedAt = now,
            UpdatedAt = now
        };
        db.FileAssets.Add(asset);
        db.ManagedObjects.Add(managedObject);
        var versionIds = Enumerable.Range(1, versionCount)
            .Select(index => Guid.ParseExact($"{prefix[..20]}{index:x12}", "N")).ToArray();
        db.FileVersions.AddRange(versionIds.Select((id, index) => new FileVersion
        {
            Id = id,
            FileAssetId = asset.Id,
            ManagedObjectId = managedObject.Id,
            VersionNumber = index + 1,
            ContentSha256 = contentHash,
            ContentType = "text/plain",
            DeduplicationScopeKey = Hash(id.ToString("N")),
            Lifecycle = FileVersionLifecycle.Ready,
            Classification = FileClassification.Normal,
            ClassificationRevision = 2,
            SearchProjectionAllowed = true,
            EmbeddingAllowed = true,
            NeedsRescan = true,
            CreatedAt = now,
            UpdatedAt = now
        }));
        await db.SaveChangesAsync(ct);
        db.FileSearchProjections.AddRange(versionIds.Select(id => new FileSearchProjection
        {
            FileVersionId = id,
            ProjectId = project,
            Classification = FileClassification.Normal,
            ClassificationRevision = 1,
            ContentSearchEnabled = true,
            EmbeddingEnabled = true,
            RedactedText = "synthetic outdated search text",
            UpdatedAt = now
        }));
        await db.SaveChangesAsync(ct);

        var lockedId = versionIds[0];
        var faultedId = versionIds[1];
        var name = $"test_file_projection_failure_{Guid.NewGuid():N}";
        await using (var setup = source.CreateCommand($$"""
            CREATE FUNCTION public.{{name}}() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                RAISE EXCEPTION 'Synthetic file projection write failure';
            END;
            $body$;
            CREATE TRIGGER {{name}} BEFORE UPDATE ON public.file_search_projections
            FOR EACH ROW WHEN (NEW.file_version_id = '{{faultedId:D}}'::uuid) EXECUTE FUNCTION public.{{name}}();
            """))
        {
            await setup.ExecuteNonQueryAsync(ct);
        }

        try
        {
            await using var heldLock = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await db.AcquireTransactionLockAsync($"file-security:{lockedId}", ct);

            var result = await reconciler.RunAsync(ct);
            result.Should().Be(new ManagedFileProjectionReconciliationResult(versionCount - 2, 1, 1));
            var projections = await db.FileSearchProjections.AsNoTracking().Where(row => row.ProjectId == project).ToArrayAsync(ct);
            projections.Should().HaveCount(versionCount);
            projections.Where(row => row.ClassificationRevision == 1).Select(row => row.FileVersionId)
                .Should().BeEquivalentTo([lockedId, faultedId]);
            projections.Where(row => row.FileVersionId != lockedId && row.FileVersionId != faultedId)
                .Should().OnlyContain(row => row.ClassificationRevision == 2 && !row.ContentSearchEnabled &&
                    !row.EmbeddingEnabled && row.InvalidatedAt.HasValue && row.RedactedText == string.Empty);
            await heldLock.CommitAsync(ct);
        }
        finally
        {
            await using var cleanup = source.CreateCommand(
                $"DROP TRIGGER IF EXISTS {name} ON public.file_search_projections; DROP FUNCTION IF EXISTS public.{name}();");
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }

        using var recovery = factory.Services.CreateScope();
        var resumed = recovery.ServiceProvider.GetRequiredService<IManagedFileProjectionReconciler>();
        (await resumed.RunAsync(ct)).Should().Be(new ManagedFileProjectionReconciliationResult(2, 0, 0));
        (await resumed.RunAsync(ct)).Should().Be(new ManagedFileProjectionReconciliationResult(0, 0, 0));
        var recovered = await db.FileSearchProjections.AsNoTracking().Where(row => row.ProjectId == project).ToArrayAsync(ct);
        recovered.Should().HaveCount(versionCount).And.OnlyContain(row => row.ClassificationRevision == 2 &&
            !row.ContentSearchEnabled && !row.EmbeddingEnabled && row.InvalidatedAt.HasValue && row.RedactedText == string.Empty);
    }

    [DockerRequiredTheory]
    [InlineData(SecurityFindingCategory.Macro)]
    [InlineData(SecurityFindingCategory.PolicyViolation)]
    public async Task Critical_assessment_quarantines_the_version_and_disables_download_and_projections(SecurityFindingCategory category)
    {
        const string scannerVersion = "fixture-scanner";
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "contexthub-critical-assessment", Guid.NewGuid().ToString("N")));
        var project = $"critical-assessment-{Guid.NewGuid():N}";
        try
        {
            await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.PostConfigure<ManagedObjectStorageOptions>(options =>
                {
                    options.Enabled = true;
                    options.RootPath = root.FullName;
                });
                services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
                {
                    options.CurrentKeyId = "critical-assessment-fixture";
                    options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                });
            }));
            using var seed = factory.Services.CreateScope();
            var services = seed.ServiceProvider;
            var actor = UseBootstrapActor(services);
            var files = services.GetRequiredService<IManagedFileService>();
            var transfers = services.GetRequiredService<IManagedTransferService>();
            var foundation = services.GetRequiredService<IPlatformFoundationStore>();
            var database = services.GetRequiredService<MemoryDbContext>();

            var objectId = await UploadAsync(transfers, project, QuarantineFixtureContent.ToArray(), "critical-assessment-upload");
            var file = await files.CreateAsync(new(objectId, "critical-assessment.txt", "text/plain", "fixture",
                "critical-assessment-register", project, ManagedFileCreateIntent.CreateNewFile), default);
            var fileId = file.FileId!.Value;
            var versionId = file.FileVersionId!.Value;
            var cleanReport = new FileSecurityAssessment(true, true, scannerVersion, "fixture-policy", []);
            var ready = await files.ApplySecurityAssessmentAsync(versionId, cleanReport, default);
            ready.Lifecycle.Should().Be(FileVersionLifecycle.Ready);
            ready.SearchProjectionAllowed.Should().BeTrue();
            ready.EmbeddingAllowed.Should().BeTrue();
            var representation = await files.AddRepresentationAsync(new(versionId, FileRepresentationKind.SearchProjection,
                Hash("synthetic projection"), FileClassification.Normal), default);
            await foundation.UpsertExplicitGrantAsync(new(null, project, actor.UserId!.Value.ToString("D"), "download",
                AuthorizationEffect.Allow, "critical-assessment-fixture", 0, "File", fileId.ToString("D")), default);

            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            var downloadEndpoint = $"/api/files/{fileId:D}/versions/{versionId:D}/downloads";
            var download = new CreateLogicalFileDownloadRequest(project, "fixture review", "before-critical-assessment");
            using var allowed = await client.PostAsJsonAsync(downloadEndpoint, download);
            allowed.StatusCode.Should().Be(HttpStatusCode.OK);

            var finding = new FileSecurityFindingDraft("synthetic-critical-rule", category, SecurityFindingSeverity.Critical,
                1m, scannerVersion, Hash("synthetic evidence"), "Synthetic critical finding");
            using var assessed = await client.PostAsJsonAsync($"/api/files/{versionId:D}/security-assessments", cleanReport with
            {
                ExpectedClassificationRevision = ready.ClassificationRevision,
                Findings = [finding]
            });
            assessed.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await assessed.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("searchProjectionAllowed").GetBoolean().Should().BeFalse();
            body.GetProperty("embeddingAllowed").GetBoolean().Should().BeFalse();

            var quarantined = await database.FileVersions.AsNoTracking().SingleAsync(row => row.Id == versionId);
            quarantined.Classification.Should().Be(FileClassification.Quarantined);
            quarantined.Lifecycle.Should().Be(FileVersionLifecycle.Quarantined);
            quarantined.ClassificationRevision.Should().Be(ready.ClassificationRevision + 1);
            var projection = await database.FileSearchProjections.AsNoTracking().SingleAsync(row => row.FileVersionId == versionId);
            projection.ClassificationRevision.Should().Be(quarantined.ClassificationRevision);
            projection.ContentSearchEnabled.Should().BeFalse();
            projection.EmbeddingEnabled.Should().BeFalse();
            projection.InvalidatedAt.Should().NotBeNull();
            (await database.FileRepresentations.AsNoTracking().SingleAsync(row => row.Id == representation.Id))
                .InvalidatedAt.Should().NotBeNull();

            using var denied = await client.PostAsJsonAsync(downloadEndpoint, download with { IdempotencyKey = "after-critical-assessment" });
            denied.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await database.ManagedTransferSessions.CountAsync(row =>
                row.FileVersionId == versionId && row.Operation == ManagedTransferOperation.Download)).Should().Be(1);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Approved_quarantine_release_requires_current_complete_covered_rescan_and_preserves_evidence()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var actor = UseBootstrapActor(services);
        var db = services.GetRequiredService<MemoryDbContext>();
        var root = Path.Combine(Path.GetTempPath(), "contexthub-quarantine-release", Guid.NewGuid().ToString("N"));
        var project = "quarantine-release-" + Guid.NewGuid().ToString("N");
        try
        {
            var files = services.GetRequiredService<IManagedFileService>();
            var (versionId, quarantinedAt, dangerousReport) = await CreateQuarantinedFileAsync(services, db, root, project);
            var report = new ManagedFileContentScanner().Scan(QuarantineFixtureContent, "text/plain", "scanner-2", "policy-2");
            var priorFinding = await db.FileSecurityFindings.AsNoTracking().SingleAsync(x => x.FileVersionId == versionId);

            var withoutApproval = () => files.ApplySecurityAssessmentAsync(versionId, report, CancellationToken.None);
            await withoutApproval.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot be downgraded*");
            // A legacy pending flag alone cannot grant authority.
            await db.FileVersions.Where(x => x.Id == versionId)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.NeedsRescan, true));
            db.ChangeTracker.Clear();
            var withoutApprovalEvent = () => files.ApplySecurityAssessmentAsync(versionId,
                report with { ExpectedClassificationRevision = quarantinedAt }, CancellationToken.None);
            await withoutApprovalEvent.Should().ThrowAsync<InvalidOperationException>().WithMessage("*requires recorded approval*");
            var approval = new ScopedQuarantineApproval(actor.UserId!.Value, versionId, quarantinedAt);
            var verifiedFiles = CreateFileService(services, db, approval);
            var denied = await verifiedFiles.RequestQuarantineReleaseAsync(new(versionId, "review", "wrong-approval", quarantinedAt), CancellationToken.None);
            denied.RequiresExternalApproval.Should().BeTrue();

            var accessor = services.GetRequiredService<IRequestActorAccessor>();
            accessor.Current = actor with { AllowedProjectIds = ["another-project"] };
            var wrongProject = () => verifiedFiles.RequestQuarantineReleaseAsync(new(versionId, "review", approval.Reference, quarantinedAt), CancellationToken.None);
            await wrongProject.Should().ThrowAsync<UnauthorizedAccessException>();
            accessor.Current = actor;

            var release = await verifiedFiles.RequestQuarantineReleaseAsync(new(versionId, "review", approval.Reference, quarantinedAt), CancellationToken.None);
            release.Should().Be(new QuarantineReleaseResult(true, false, quarantinedAt + 1, FileVersionLifecycle.Quarantined));
            var reviewRevision = release.ClassificationRevision;
            var pending = await db.FileVersions.AsNoTracking().SingleAsync(x => x.Id == versionId);
            pending.Classification.Should().Be(FileClassification.Quarantined);
            pending.NeedsRescan.Should().BeTrue();
            pending.SearchProjectionAllowed.Should().BeFalse();
            var missingRevision = () => files.ApplySecurityAssessmentAsync(versionId, report, CancellationToken.None);
            await missingRevision.Should().ThrowAsync<FileClassificationConflictException>();
            using var client = environment.GetFactory().CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            var assessmentEndpoint = $"/api/files/{versionId:D}/security-assessments";
            using var staleAssessment = await client.PostAsJsonAsync(assessmentEndpoint,
                report with { ExpectedClassificationRevision = quarantinedAt });
            using var staleRelease = await client.PostAsJsonAsync($"/api/files/{versionId:D}/quarantine-release", new
            {
                reason = "retry",
                externalApprovalReference = approval.Reference,
                expectedClassificationRevision = quarantinedAt
            });
            foreach (var conflict in new[] { staleAssessment, staleRelease })
            {
                conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
                var problem = await conflict.Content.ReadFromJsonAsync<JsonElement>();
                problem.GetProperty("code").GetString().Should().Be("FileClassificationConflict");
                problem.GetRawText().Should().NotContain(versionId.ToString("D")).And.NotContain(approval.Reference);
            }

            await AssertReleaseLifecycleConflictAsync(client, db, versionId, reviewRevision, approval.Reference);

            var complete = report with
            {
                ExpectedClassificationRevision = reviewRevision,
                CompletedScannerRuleIds = dangerousReport.Findings.Select(x => x.ScannerRuleId).ToArray()
            };
            foreach (var incomplete in new[]
            {
                complete with { ScannerAvailable = false },
                complete with { ParserSupported = false },
                complete with { ScannerSetVersion = "scanner-1" },
                complete with { SecurityPolicyVersion = "policy-1" },
                complete with { CompletedScannerRuleIds = ["different-rule"] },
                complete with { CompletedScannerRuleIds = null }
            })
            {
                var held = await files.ApplySecurityAssessmentAsync(versionId, incomplete, CancellationToken.None);
                held.Classification.Should().Be(FileClassification.Quarantined);
                held.Lifecycle.Should().Be(FileVersionLifecycle.Quarantined);
                held.ClassificationRevision.Should().Be(reviewRevision);
                held.NeedsRescan.Should().BeTrue();
                held.SearchProjectionAllowed.Should().BeFalse();
            }
            (await db.FileVersions.AsNoTracking().SingleAsync(x => x.Id == versionId)).LastScanAt.Should().Be(pending.LastScanAt);
            (await db.FileSecurityFindings.AsNoTracking().SingleAsync(x => x.FileVersionId == versionId))
                .Disposition.Should().Be(SecurityFindingDisposition.Confirmed);

            using var clearedResponse = await client.PostAsJsonAsync(assessmentEndpoint, complete);
            clearedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            db.ChangeTracker.Clear();
            var cleared = await db.FileVersions.AsNoTracking().SingleAsync(x => x.Id == versionId);
            cleared.Classification.Should().Be(FileClassification.Normal);
            cleared.Lifecycle.Should().Be(FileVersionLifecycle.Ready);
            cleared.ClassificationRevision.Should().Be(reviewRevision + 1);
            cleared.NeedsRescan.Should().BeFalse();
            await AssertReleaseLifecycleConflictAsync(client, db, versionId, cleared.ClassificationRevision, approval.Reference);
            var historical = await db.FileSecurityFindings.AsNoTracking().SingleAsync(x => x.FileVersionId == versionId);
            historical.Should().BeEquivalentTo(priorFinding, options => options.Excluding(x => x.Disposition));
            historical.Disposition.Should().Be(SecurityFindingDisposition.Resolved);
            var projection = await db.FileSearchProjections.AsNoTracking().SingleAsync(x => x.FileVersionId == versionId);
            projection.ClassificationRevision.Should().Be(cleared.ClassificationRevision);
            projection.RedactedText.Should().BeEmpty();
            var events = await db.FileAccessEvents.AsNoTracking().Where(x => x.FileVersionId == versionId).ToArrayAsync();
            events.Should().ContainSingle(x => x.FileAssetId == cleared.FileAssetId && x.Operation == FileOperation.SecurityRelease && x.Allowed &&
                x.ReasonCode == $"ExternalApprovalVerifiedRescanRequired:{reviewRevision.ToString(CultureInfo.InvariantCulture)}");
            events.Should().ContainSingle(x => x.Operation == FileOperation.SecurityRescan && x.Allowed &&
                x.ReasonCode == "QuarantineClearedAfterVerifiedRescan");
            events.Should().Contain(x => x.Operation == FileOperation.SecurityRescan && !x.Allowed && x.ReasonCode == "ScannerRuleCoverageRequired");

            var repeated = await files.ApplySecurityAssessmentAsync(versionId, dangerousReport, CancellationToken.None);
            repeated.Classification.Should().Be(FileClassification.Quarantined);
            (await db.FileSecurityFindings.AsNoTracking().SingleAsync(x => x.FileVersionId == versionId))
                .Disposition.Should().Be(SecurityFindingDisposition.Confirmed);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task AssertReleaseLifecycleConflictAsync(HttpClient client, MemoryDbContext db, Guid versionId,
        long currentRevision, string externalApprovalReference)
    {
        const string reason = "synthetic release request evidence";
        var versionBefore = await db.FileVersions.AsNoTracking().SingleAsync(item => item.Id == versionId);
        var auditBefore = await db.FileAccessEvents.CountAsync(item => item.FileVersionId == versionId);

        using var response = await client.PostAsJsonAsync($"/api/files/{versionId:D}/quarantine-release", new
        {
            reason,
            externalApprovalReference,
            expectedClassificationRevision = currentRevision
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("code").GetString().Should().Be("FileQuarantineReleaseConflict");
        problem.GetRawText().Should().NotContain(reason).And.NotContain(externalApprovalReference).And.NotContain(versionId.ToString("D"));
        (await db.FileVersions.AsNoTracking().SingleAsync(item => item.Id == versionId)).Should().BeEquivalentTo(versionBefore);
        (await db.FileAccessEvents.CountAsync(item => item.FileVersionId == versionId)).Should().Be(auditBefore);
    }

    [DockerRequiredFact]
    public async Task Approved_quarantine_rescan_retains_reproduced_high_findings_and_accepts_only_one_concurrent_completion()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var actor = UseBootstrapActor(services);
        var db = services.GetRequiredService<MemoryDbContext>();
        var root = Path.Combine(Path.GetTempPath(), "contexthub-quarantine-race", Guid.NewGuid().ToString("N"));
        var project = "quarantine-race-" + Guid.NewGuid().ToString("N");
        try
        {
            var (versionId, quarantinedAt, dangerousReport) = await CreateQuarantinedFileAsync(services, db, root, project);
            var approval = new ScopedQuarantineApproval(actor.UserId!.Value, versionId, quarantinedAt);
            var verifiedFiles = CreateFileService(services, db, approval);
            var release = await verifiedFiles.RequestQuarantineReleaseAsync(new(versionId, "review", approval.Reference, quarantinedAt), CancellationToken.None);
            var reproducedFinding = dangerousReport.Findings.Single();
            var rules = new[] { reproducedFinding.ScannerRuleId };
            var held = await verifiedFiles.ApplySecurityAssessmentAsync(versionId, dangerousReport with
            {
                Findings = [reproducedFinding with { Severity = SecurityFindingSeverity.Low }],
                ExpectedClassificationRevision = release.ClassificationRevision,
                CompletedScannerRuleIds = rules
            }, CancellationToken.None);
            held.Classification.Should().Be(FileClassification.Quarantined);
            held.Lifecycle.Should().Be(FileVersionLifecycle.Quarantined);
            var heldRevision = held.ClassificationRevision;
            var persistedFinding = await db.FileSecurityFindings.AsNoTracking().SingleAsync(x => x.FileVersionId == versionId);
            persistedFinding.Disposition.Should().Be(SecurityFindingDisposition.Confirmed);
            persistedFinding.Severity.Should().Be(reproducedFinding.Severity);
            var usedApproval = await verifiedFiles.RequestQuarantineReleaseAsync(new(versionId, "review", approval.Reference, heldRevision), CancellationToken.None);
            usedApproval.RequiresExternalApproval.Should().BeTrue();

            var newApproval = new ScopedQuarantineApproval(actor.UserId.Value, versionId, heldRevision);
            var newRelease = await CreateFileService(services, db, newApproval).RequestQuarantineReleaseAsync(
                new(versionId, "review", newApproval.Reference, heldRevision), CancellationToken.None);
            var clean = dangerousReport with
            {
                Findings = [],
                ExpectedClassificationRevision = newRelease.ClassificationRevision,
                CompletedScannerRuleIds = rules
            };
            async Task<bool> CompleteInFreshScopeAsync()
            {
                using var candidate = environment.GetFactory().Services.CreateScope();
                candidate.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = actor;
                try
                {
                    var result = await candidate.ServiceProvider.GetRequiredService<IManagedFileService>()
                        .ApplySecurityAssessmentAsync(versionId, clean, CancellationToken.None);
                    result.Classification.Should().Be(FileClassification.Normal);
                    return true;
                }
                catch (FileClassificationConflictException)
                {
                    return false;
                }
            }

            (await Task.WhenAll(CompleteInFreshScopeAsync(), CompleteInFreshScopeAsync())).Should().BeEquivalentTo(new[] { true, false });
            var events = await db.FileAccessEvents.AsNoTracking().Where(x => x.FileVersionId == versionId && x.Operation == FileOperation.SecurityRescan).ToArrayAsync();
            events.Should().ContainSingle(x => x.Allowed && x.ReasonCode == "QuarantineClearedAfterVerifiedRescan");
            events.Should().ContainSingle(x => !x.Allowed && x.ReasonCode == "RescanConfirmedHighFinding");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Dedup_is_concurrency_safe_and_does_not_disclose_cross_owner_existence_or_unassigned_files()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var owner = UseBootstrapActor(scope.ServiceProvider);
        var accessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var root = Path.Combine(Path.GetTempPath(), "contexthub-wave3-dedup", Guid.NewGuid().ToString("N"));
        var transfer = CreateTransfer(scope.ServiceProvider, db, root);
        var projectId = "wave-3-dedup-" + Guid.NewGuid().ToString("N");
        var bytes = "same authorized content"u8.ToArray();
        try
        {
            var objectA = await UploadAsync(transfer, projectId, bytes, "race-a");
            var objectB = await UploadAsync(transfer, projectId, bytes, "race-b");
            async Task<ManagedFileCreateResult> CreateFromFreshScope(Guid objectId, string key)
            {
                using var child = environment.GetFactory().Services.CreateScope();
                child.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = owner;
                return await child.ServiceProvider.GetRequiredService<IManagedFileService>().CreateAsync(
                    new(objectId, "race.txt", "text/plain", "concurrency", key, projectId, ManagedFileCreateIntent.CreateNewFile), CancellationToken.None);
            }

            var concurrent = await Task.WhenAll(CreateFromFreshScope(objectA, "race-create-a"), CreateFromFreshScope(objectB, "race-create-b"));
            concurrent.Select(x => x.Outcome).Should().Contain(ManagedFileCreateOutcome.Created).And.Contain(ManagedFileCreateOutcome.ExactDuplicate);
            var fileId = concurrent.Single(x => x.Outcome == ManagedFileCreateOutcome.Created).FileId;
            (await db.FileVersions.CountAsync(x => x.FileAssetId == fileId)).Should().Be(1);

            var unassignedObject = await UploadAsync(transfer, projectId, "unassigned"u8.ToArray(), "unassigned-upload");
            var unassigned = await scope.ServiceProvider.GetRequiredService<IManagedFileService>().CreateAsync(
                new(unassignedObject, "private-draft.txt", "text/plain", "draft", "unassigned-create", Intent: ManagedFileCreateIntent.CreateNewFile), CancellationToken.None);
            (await db.FileAssets.SingleAsync(x => x.Id == unassigned.FileId)).State.Should().Be(FileAssetState.Unassigned);

            var secondUser = new TenantUser
            {
                TenantId = owner.TenantId!.Value,
                Username = "wave3-member-" + Guid.NewGuid().ToString("N"),
                DisplayName = "Wave 3 Member",
                Email = Guid.NewGuid().ToString("N") + "@example.test",
                PasswordHash = "not-used",
                Role = TenantUserRole.Member,
                Status = TenantUserStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            db.TenantUsers.Add(secondUser);
            await db.SaveChangesAsync();
            var member = new ContextHubRequestActor(
                secondUser.TenantId,
                secondUser.Id,
                secondUser.Username,
                secondUser.Role,
                [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite],
                [],
                IsAuthenticated: true);
            accessor.Current = member;
            var memberObject = await UploadAsync(transfer, projectId, bytes, "member-upload");
            var memberCreate = await scope.ServiceProvider.GetRequiredService<IManagedFileService>().CreateAsync(
                new(memberObject, "race.txt", "text/plain", "member", "member-create", projectId, ManagedFileCreateIntent.CreateNewFile), CancellationToken.None);
            memberCreate.Outcome.Should().Be(ManagedFileCreateOutcome.Created, "another owner's matching file and hash must be non-observable");
            memberCreate.CandidateFileIds.Should().BeEmpty();
            var readUnassigned = () => scope.ServiceProvider.GetRequiredService<IManagedFileService>().AuthorizeOperationAsync(unassigned.FileVersionId!.Value, FileOperation.Metadata, "inspect", CancellationToken.None);
            await readUnassigned.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*not available*");

            var memberUnassignedObject = await UploadAsync(transfer, projectId, "member unassigned"u8.ToArray(), "member-unassigned-upload");
            var memberUnassigned = await scope.ServiceProvider.GetRequiredService<IManagedFileService>().CreateAsync(
                new(memberUnassignedObject, "member-private-draft.txt", "text/plain", "member draft", "member-unassigned-create", Intent: ManagedFileCreateIntent.CreateNewFile), CancellationToken.None);
            var files = scope.ServiceProvider.GetRequiredService<IManagedFileService>();
            var privateVersionId = memberUnassigned.FileVersionId!.Value;
            (await files.AuthorizeOperationAsync(privateVersionId, FileOperation.Metadata, "uploader-inspect", CancellationToken.None))
                .Allowed.Should().BeTrue();
            (await files.AuthorizeOperationAsync(privateVersionId, FileOperation.Read, "uploader-read", CancellationToken.None))
                .ReasonCode.Should().Be("SecurityScanRequired");

            var readService = scope.ServiceProvider.GetRequiredService<IManagedFileReadService>();
            accessor.Current = owner;
            const string privateReadPurpose = "non-uploader-business-read";
            foreach (var operation in new[] { FileOperation.Metadata, FileOperation.Read })
            {
                var authorize = () => files.AuthorizeOperationAsync(privateVersionId, operation, privateReadPurpose, CancellationToken.None);
                await authorize.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("File version is not available.");
            }

            (await db.FileAccessEvents.AnyAsync(entry => entry.FileVersionId == privateVersionId && entry.Purpose == privateReadPurpose))
                .Should().BeFalse();
            (await files.ListAsync(projectId, 100, CancellationToken.None))
                .Should().NotContain(item => item.FileId == memberUnassigned.FileId);
            var privateFileId = Assert.IsType<Guid>(memberUnassigned.FileId);
            (await readService.ListVersionsAsync(projectId, privateFileId, 20, 0, CancellationToken.None)).Should().BeNull();
            (await files.AuthorizeOperationAsync(privateVersionId, FileOperation.SecurityRescan, "security-review", CancellationToken.None))
                .Allowed.Should().BeTrue();
        }
        finally
        {
            accessor.Current = owner;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Managed_file_dedup_dlp_projection_release_and_deletion_paths_are_fail_closed_and_replay_safe()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var actor = UseBootstrapActor(scope.ServiceProvider);
        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var root = Path.Combine(Path.GetTempPath(), "contexthub-wave3-files", Guid.NewGuid().ToString("N"));
        var transfer = CreateTransfer(scope.ServiceProvider, db, root);
        var files = scope.ServiceProvider.GetRequiredService<IManagedFileService>();
        var projectId = "wave-3-files-" + Guid.NewGuid().ToString("N");
        var payload = "wave 3 benign fixture person@example.test"u8.ToArray();

        try
        {
            var firstObjectId = await UploadAsync(transfer, projectId, payload, "first");
            var unpinnedSession = await transfer.CreateDownloadAsync(
                new(projectId, firstObjectId, "review", "before-file-registration"), CancellationToken.None);
            var first = await files.CreateAsync(new(firstObjectId, "security.txt", "text/plain", "test", "create-1", projectId, ManagedFileCreateIntent.CreateNewFile), CancellationToken.None);
            first.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
            first.Classification.Should().Be(FileClassification.Restricted, "new files must fail closed until scanned");
            var unscannedDownload = () => transfer.CreateDownloadAsync(new(projectId, firstObjectId, "review", "download-unscanned", FileVersionId: first.FileVersionId), CancellationToken.None);
            await unscannedDownload.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*successfully scanned*");

            var duplicateObjectId = await UploadAsync(transfer, projectId, payload, "duplicate");
            var duplicate = await files.CreateAsync(new(duplicateObjectId, "security.txt", "text/plain", "test", "create-2", projectId), CancellationToken.None);
            duplicate.Outcome.Should().Be(ManagedFileCreateOutcome.ExactDuplicate);
            duplicate.FileId.Should().Be(first.FileId);
            duplicate.FileVersionId.Should().Be(first.FileVersionId);
            (await db.ManagedObjects.SingleAsync(x => x.Id == duplicateObjectId)).State.Should().Be(ManagedObjectState.Orphaned);

            var changedObjectId = await UploadAsync(transfer, projectId, "different content"u8.ToArray(), "changed");
            var possible = await files.CreateAsync(new(changedObjectId, "security.txt", "text/plain", "test", "create-3", projectId), CancellationToken.None);
            possible.Outcome.Should().Be(ManagedFileCreateOutcome.PossibleExistingFile);
            var version2 = await files.CreateAsync(new(changedObjectId, "security.txt", "text/plain", "test", "create-4", projectId, ManagedFileCreateIntent.CreateNewVersion, first.FileId), CancellationToken.None);
            version2.VersionNumber.Should().Be(2);

            var aliasObjectId = await UploadAsync(transfer, projectId, payload, "alias");
            var semanticDecision = await files.CreateAsync(new(aliasObjectId, "alternate-name.txt", "text/plain", "test", "create-5", projectId), CancellationToken.None);
            semanticDecision.Outcome.Should().Be(ManagedFileCreateOutcome.RequiresSemanticPurposeDecision);
            var alias = await files.CreateAsync(new(aliasObjectId, "alternate-name.txt", "text/plain", "test", "create-6", projectId, ManagedFileCreateIntent.CreateSeparateLogicalFile, SemanticPurposeConfirmed: true), CancellationToken.None);
            alias.BinaryReused.Should().BeTrue();
            (await db.FileVersions.SingleAsync(x => x.Id == alias.FileVersionId)).ManagedObjectId.Should().Be(firstObjectId);

            var scanner = new ManagedFileContentScanner();
            var sensitive = scanner.Scan(payload, "text/plain", "scanner-1", "policy-1");
            var assessed = await files.ApplySecurityAssessmentAsync(first.FileVersionId!.Value, sensitive, CancellationToken.None);
            assessed.Classification.Should().Be(FileClassification.Sensitive);
            assessed.Lifecycle.Should().Be(FileVersionLifecycle.Ready);

            var foundation = scope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
            var ruleRequest = new AuthorizationRuleUpsertRequest(Guid.NewGuid(), projectId, actor.UserId!.Value.ToString("D"),
                "download", AuthorizationEffect.Allow, "integration-test", 0, "File", first.FileId!.Value.ToString("D"));
            await foundation.UpsertExplicitGrantAsync(ruleRequest, CancellationToken.None);
            var pinnedSession = await transfer.CreateDownloadAsync(new(projectId, firstObjectId, "review",
                "before-policy-change", FileVersionId: first.FileVersionId), CancellationToken.None);
            await foundation.UpsertExplicitGrantAsync(ruleRequest with
            {
                Effect = AuthorizationEffect.Deny,
                ExpectedRevision = 1
            }, CancellationToken.None);
            await using var deniedContent = new MemoryStream();
            var revokedGrant = () => transfer.CopyRangeAsync(new(pinnedSession.SessionId, pinnedSession.Capability,
                pinnedSession.Revision, "revoked-grant", 0, payload.Length), deniedContent, CancellationToken.None);
            await revokedGrant.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*effective rights*");
            deniedContent.Length.Should().Be(0);
            await foundation.UpsertExplicitGrantAsync(ruleRequest with
            {
                ExpectedRevision = 2
            }, CancellationToken.None);
            var unpinnedRead = () => transfer.CopyRangeAsync(new(unpinnedSession.SessionId, unpinnedSession.Capability,
                unpinnedSession.Revision, "no-longer-unlinked", 0, payload.Length), deniedContent, CancellationToken.None);
            await unpinnedRead.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*FileVersion*");
            deniedContent.Length.Should().Be(0);

            var olderPin = await transfer.CreateDownloadAsync(new(projectId, firstObjectId, "review",
                "still-authorized-old-version", FileVersionId: first.FileVersionId), CancellationToken.None);
            await using var allowedContent = new MemoryStream();
            await transfer.CopyRangeAsync(new(olderPin.SessionId, olderPin.Capability, olderPin.Revision,
                "older-version-range", 0, payload.Length), allowedContent, CancellationToken.None);
            allowedContent.ToArray().Should().Equal(payload);

            await files.ApplySecurityAssessmentAsync(alias.FileVersionId!.Value, sensitive, CancellationToken.None);
            var representation = await files.AddRepresentationAsync(new(first.FileVersionId.Value, FileRepresentationKind.SearchProjection, Hash("projection"), FileClassification.Sensitive), CancellationToken.None);
            representation.InvalidatedAt.Should().BeNull();
            var quarantined = await files.ApplySecurityAssessmentAsync(first.FileVersionId.Value, scanner.Scan("EICAR-STANDARD-ANTIVIRUS-TEST-FILE"u8, "text/plain", "scanner-2", "policy-2"), CancellationToken.None);
            quarantined.Classification.Should().Be(FileClassification.Quarantined);
            quarantined.SearchProjectionAllowed.Should().BeFalse();
            using var rangeScope = environment.GetFactory().Services.CreateScope();
            UseBootstrapActor(rangeScope.ServiceProvider);
            var rangeDb = rangeScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var rangeTransfer = CreateTransfer(rangeScope.ServiceProvider, rangeDb, root);
            var quarantinedRead = () => rangeTransfer.CopyRangeAsync(new(pinnedSession.SessionId, pinnedSession.Capability,
                pinnedSession.Revision, "after-quarantine", 0, payload.Length), deniedContent, CancellationToken.None);
            await quarantinedRead.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*successfully scanned*");
            deniedContent.Length.Should().Be(0);
            var unchanged = await rangeDb.ManagedTransferSessions.AsNoTracking()
                .SingleAsync(session => session.Id == pinnedSession.SessionId);
            unchanged.Revision.Should().Be(pinnedSession.Revision);
            unchanged.UsedBytes.Should().Be(0);
            (await rangeDb.ManagedTransferOperationRecords.CountAsync(row => row.SessionId == pinnedSession.SessionId)).Should().Be(1);
            (await db.FileRepresentations.SingleAsync(x => x.Id == representation.Id)).InvalidatedAt.Should().NotBeNull();
            var projection = await db.FileSearchProjections.SingleAsync(x => x.FileVersionId == first.FileVersionId);
            projection.ContentSearchEnabled.Should().BeFalse();
            projection.EmbeddingEnabled.Should().BeFalse();
            projection.RedactedText.Should().BeEmpty();
            var missingLogicalRef = () => transfer.CreateDownloadAsync(new(projectId, firstObjectId, "review", "download-no-file-ref"), CancellationToken.None);
            await missingLogicalRef.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*FileVersion*");
            var quarantinedDownload = () => transfer.CreateDownloadAsync(new(projectId, firstObjectId, "review", "download-quarantined", FileVersionId: first.FileVersionId), CancellationToken.None);
            await quarantinedDownload.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*successfully scanned*");

            var release = await files.RequestQuarantineReleaseAsync(new(first.FileVersionId.Value, "false-positive review", "unverified-approval", quarantined.ClassificationRevision), CancellationToken.None);
            release.RequiresExternalApproval.Should().BeTrue();
            release.StartedRescan.Should().BeFalse();
            (await db.FileVersions.SingleAsync(x => x.Id == first.FileVersionId)).Lifecycle.Should().Be(FileVersionLifecycle.Quarantined);

            actorAccessor.Current = actor with { Role = TenantUserRole.Member, Scopes = [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite] };
            var unauthorizedDelete = () => files.RequestDeleteAsync(new(first.FileId!.Value, "unauthorized quarantine delete", "delete-without-security"), CancellationToken.None);
            await unauthorizedDelete.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*security:manage*");
            (await db.FileDeletionRecords.AnyAsync(x => x.FileAssetId == first.FileId)).Should().BeFalse();
            actorAccessor.Current = actor;

            db.FileRelations.Add(new FileRelation { FileAssetId = first.FileId!.Value, Kind = FileRelationKind.LegalHold, TargetProjectId = projectId, TargetId = "hold-1", Purpose = "retention", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            var blockedDelete = await files.RequestDeleteAsync(new(first.FileId.Value, "retention", "delete-1"), CancellationToken.None);
            blockedDelete.State.Should().Be(FileDeletionState.DeleteRequested);
            blockedDelete.RequiresUserDecision.Should().BeTrue();
            var replay = await files.RequestDeleteAsync(new(first.FileId.Value, "retention", "delete-1"), CancellationToken.None);
            replay.Records.Select(x => x.Id).Should().BeEquivalentTo(blockedDelete.Records.Select(x => x.Id));
            (await db.FileAssets.SingleAsync(x => x.Id == first.FileId)).State.Should().Be(FileAssetState.Active);

            actor.Username.Should().NotContain("ChatGPT").And.NotContain("Codex").And.NotContain("Gemini");
        }
        finally
        {
            actorAccessor.Current = actor;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Canonical_tag_self_merge_is_rejected_without_changing_bindings_or_audit()
    {
        var factory = environment.GetFactory();
        var projectId = $"canonical-tag-invariant-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var tag = new CanonicalTagDefinition
        {
            ProjectId = projectId,
            CanonicalName = "Synthetic tag",
            NormalizedName = "synthetic-tag",
            CreatedAt = now,
            UpdatedAt = now
        };
        using (var setup = factory.Services.CreateScope())
        {
            var actor = UseBootstrapActor(setup.ServiceProvider);
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            tag.TenantId = actor.TenantId;
            tag.OwnerUserId = actor.UserId;
            db.CanonicalTagDefinitions.Add(tag);
            await db.SaveChangesAsync();
            db.CanonicalTagBindings.Add(new CanonicalTagBinding
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = projectId,
                DefinitionId = tag.Id,
                ResourceType = "File",
                ResourceId = "synthetic-file",
                Source = "Manual",
                Confidence = 1m,
                Status = "Active",
                CreatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using (var operation = factory.Services.CreateScope())
        {
            UseBootstrapActor(operation.ServiceProvider);
            var service = operation.ServiceProvider.GetRequiredService<ICanonicalTagGovernanceService>();
            var preview = () => service.PreviewMergeAsync(projectId, tag.Id, tag.Id, CancellationToken.None);
            var apply = () => service.ApplyMergeAsync(projectId, tag.Id, tag.Id, tag.Revision, CancellationToken.None);
            await preview.Should().ThrowAsync<InvalidOperationException>().WithMessage("A tag cannot merge into itself.");
            await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage("A tag cannot merge into itself.");
        }

        using var verification = factory.Services.CreateScope();
        var verificationDb = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var definition = await verificationDb.CanonicalTagDefinitions.AsNoTracking().SingleAsync(item => item.Id == tag.Id);
        definition.Status.Should().Be(CanonicalTagStatus.Active);
        definition.Revision.Should().Be(tag.Revision);
        definition.RedirectToId.Should().BeNull();
        var binding = await verificationDb.CanonicalTagBindings.AsNoTracking().SingleAsync(item => item.DefinitionId == tag.Id);
        binding.Status.Should().Be("Active");
        binding.LastValidatedAt.Should().BeNull();
        (await verificationDb.CanonicalTagAliases.AnyAsync(item => item.DefinitionId == tag.Id)).Should().BeFalse();
        (await verificationDb.CanonicalTagGovernanceProposals.AnyAsync(item => item.SourceDefinitionId == tag.Id)).Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Canonical_tag_merge_preserves_definition_owner_when_run_by_a_tenant_administrator()
    {
        var factory = environment.GetFactory();
        var projectId = $"canonical-tag-merge-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        Guid actorId;
        Guid ownerId;
        CanonicalTagDefinition source;
        CanonicalTagDefinition target;
        CanonicalTagMergePreview preview;
        using (var setup = factory.Services.CreateScope())
        {
            var administrator = UseBootstrapActor(setup.ServiceProvider);
            administrator.IsAdmin.Should().BeTrue();
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            actorId = administrator.UserId!.Value;
            var owner = new TenantUser
            {
                TenantId = administrator.TenantId!.Value,
                Username = $"tag-owner-{Guid.NewGuid():N}",
                DisplayName = "Synthetic Tag Owner",
                Role = TenantUserRole.Member,
                Status = TenantUserStatus.Active,
                CreatedAt = now,
                UpdatedAt = now
            };
            ownerId = owner.Id;
            db.TenantUsers.Add(owner);
            await db.SaveChangesAsync();

            source = Definition("Old Tag", "old-tag");
            target = Definition("New Tag", "new-tag");
            db.CanonicalTagDefinitions.AddRange(source, target);
            await db.SaveChangesAsync();

            db.CanonicalTagBindings.AddRange(
                Binding(source.Id, ownerId, "owned-resource"),
                Binding(source.Id, actorId, "legacy-resource"),
                Binding(target.Id, actorId, "owned-resource"));
            await db.SaveChangesAsync();

            CanonicalTagDefinition Definition(string name, string normalizedName) => new()
            {
                TenantId = owner.TenantId,
                OwnerUserId = ownerId,
                ProjectId = projectId,
                CanonicalName = name,
                NormalizedName = normalizedName,
                CreatedAt = now,
                UpdatedAt = now
            };
            CanonicalTagBinding Binding(Guid definitionId, Guid bindingOwnerId, string resourceId) => new()
            {
                TenantId = owner.TenantId,
                OwnerUserId = bindingOwnerId,
                DefinitionId = definitionId,
                ProjectId = projectId,
                ResourceType = "Skill",
                ResourceId = resourceId,
                Status = "Active",
                CreatedAt = now
            };
        }

        using (var operation = factory.Services.CreateScope())
        {
            UseBootstrapActor(operation.ServiceProvider);
            var service = operation.ServiceProvider.GetRequiredService<ICanonicalTagGovernanceService>();
            preview = await service.PreviewMergeAsync(projectId, source.Id, target.Id, CancellationToken.None);
            preview.AffectedBindings.Should().Be(1);
            preview.ConflictingBindings.Should().Be(0);
            preview.SampleResourceIds.Should().Equal("Skill:owned-resource");
            await service.ApplyMergeAsync(projectId, source.Id, target.Id, source.Revision, CancellationToken.None);
        }

        using var verification = factory.Services.CreateScope();
        var verificationDb = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var redirect = await verificationDb.CanonicalTagDefinitions.AsNoTracking().SingleAsync(item => item.Id == source.Id);
        redirect.Status.Should().Be(CanonicalTagStatus.Superseded);
        redirect.RedirectToId.Should().Be(target.Id);
        var alias = await verificationDb.CanonicalTagAliases.AsNoTracking().SingleAsync(item => item.DefinitionId == target.Id);
        alias.OwnerUserId.Should().Be(ownerId);
        alias.TenantId.Should().Be(target.TenantId);
        alias.NormalizedAlias.Should().Be(source.NormalizedName);

        var bindings = await verificationDb.CanonicalTagBindings.AsNoTracking()
            .Where(item => item.DefinitionId == source.Id || item.DefinitionId == target.Id).ToArrayAsync();
        var migrated = bindings.Should().ContainSingle(item => item.DefinitionId == target.Id && item.OwnerUserId == ownerId).Subject;
        migrated.Status.Should().Be("Active");
        migrated.TenantId.Should().Be(target.TenantId);
        migrated.ResourceId.Should().Be("owned-resource");
        bindings.Should().ContainSingle(item => item.DefinitionId == source.Id && item.OwnerUserId == ownerId && item.Status == "Superseded");
        bindings.Where(item => item.OwnerUserId == actorId).Should().HaveCount(2).And.OnlyContain(item => item.Status == "Active");

        var proposal = await verificationDb.CanonicalTagGovernanceProposals.AsNoTracking()
            .SingleAsync(item => item.SourceDefinitionId == source.Id);
        proposal.OwnerUserId.Should().Be(actorId);
        proposal.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Applied);
        proposal.AffectedBindingCount.Should().Be(preview.AffectedBindings);
    }

    [DockerRequiredFact]
    public async Task Canonical_tag_confirmation_rejects_equal_count_impact_drift_and_replays_the_original_receipt()
    {
        var factory = environment.GetFactory();
        var projectId = $"canonical-confirm-merge-{Guid.NewGuid():N}";
        CanonicalTagDefinition source;
        CanonicalTagDefinition target;
        Guid conflictingBindingId;
        using (var setup = factory.Services.CreateScope())
        {
            var actor = UseBootstrapActor(setup.ServiceProvider);
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            source = Definition("source");
            target = Definition("target");
            db.CanonicalTagDefinitions.AddRange(source, target);
            await db.SaveChangesAsync();
            var conflict = Binding(target, "first");
            conflictingBindingId = conflict.Id;
            db.CanonicalTagBindings.AddRange(Binding(source, "first"), Binding(source, "second"), conflict);
            await db.SaveChangesAsync();

            CanonicalTagDefinition Definition(string name) => new()
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = projectId,
                CanonicalName = name,
                NormalizedName = name,
                Revision = 1
            };

            CanonicalTagBinding Binding(CanonicalTagDefinition definition, string resourceId) => new()
            {
                TenantId = definition.TenantId,
                OwnerUserId = definition.OwnerUserId,
                ProjectId = projectId,
                DefinitionId = definition.Id,
                ResourceType = "Skill",
                ResourceId = resourceId,
                Status = "Active",
                EvidenceRef = $"confirmation-fixture:{definition.Id:D}:{resourceId}"
            };
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var root = $"/api/canonical-tags/{projectId}";
        var previewUrl = $"{root}/merge-preview?sourceId={source.Id:D}&targetId={target.Id:D}";
        var original = (await client.GetFromJsonAsync<CanonicalTagMergePreview>(previewUrl))!;
        original.Confirmation.Should().NotBeNull();
        original.ConflictingBindings.Should().Be(1);
        using (var readOnly = factory.Services.CreateScope())
        {
            var actor = UseBootstrapActor(readOnly.ServiceProvider);
            readOnly.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = actor with { Scopes = [SecurityScopes.MemoryRead] };
            var service = readOnly.ServiceProvider.GetRequiredService<ICanonicalTagGovernanceService>();
            var preview = await service.PreviewMergeAsync(projectId, source.Id, target.Id, default);
            preview.ConflictingBindings.Should().Be(original.ConflictingBindings);
            preview.Confirmation.Should().BeNull();
            Func<Task> attempt = () => service.ConfirmMergeAsync(projectId, Confirm(original.Confirmation!, "read-only"), default);
            await attempt.Should().ThrowAsync<UnauthorizedAccessException>();
        }
        using (var change = factory.Services.CreateScope())
        {
            var db = change.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var binding = await db.CanonicalTagBindings.SingleAsync(item => item.Id == conflictingBindingId);
            binding.ResourceId = "second";
            await db.SaveChangesAsync();
        }

        using var stale = await client.PostAsJsonAsync($"{root}/merge/confirm", Confirm(original.Confirmation!, "stale"));
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("MergeObservationChanged");
        var current = (await client.GetFromJsonAsync<CanonicalTagMergePreview>(previewUrl))!;
        current.ConflictingBindings.Should().Be(original.ConflictingBindings);
        current.AffectedBindings.Should().Be(original.AffectedBindings);
        current.Confirmation!.SourceRevision.Should().Be(original.Confirmation!.SourceRevision);
        current.Confirmation.TargetRevision.Should().Be(original.Confirmation.TargetRevision);
        current.Confirmation.ImpactSha256.Should().NotBe(original.Confirmation.ImpactSha256);

        var request = Confirm(current.Confirmation, "confirmed");
        using var wrongProject = await client.PostAsJsonAsync($"/api/canonical-tags/{projectId}-other/merge/confirm", request);
        wrongProject.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var accepted = await client.PostAsJsonAsync($"{root}/merge/confirm", request);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        accepted.Headers.CacheControl!.NoStore.Should().BeTrue();
        var receipt = (await accepted.Content.ReadFromJsonAsync<CanonicalTagMergeConfirmationResult>())!;
        receipt.Replayed.Should().BeFalse();
        receipt.AffectedBindings.Should().Be(2);
        receipt.ConflictingBindings.Should().Be(1);

        using var replay = await client.PostAsJsonAsync($"{root}/merge/confirm", request);
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        (await replay.Content.ReadFromJsonAsync<CanonicalTagMergeConfirmationResult>()).Should().Be(receipt with { Replayed = true });
        using var keyMismatch = await client.PostAsJsonAsync($"{root}/merge/confirm", request with { ImpactSha256 = original.Confirmation.ImpactSha256 });
        keyMismatch.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await keyMismatch.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("RequestIdentityMismatch");

        using var readBack = factory.Services.CreateScope();
        var verified = readBack.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var durable = await verified.CanonicalTagMergeReceipts.AsNoTracking().SingleAsync(item => item.ProjectId == projectId);
        durable.Id.Should().Be(receipt.ReceiptId);
        var finalSource = await verified.CanonicalTagDefinitions.AsNoTracking().SingleAsync(item => item.Id == source.Id);
        finalSource.Status.Should().Be(CanonicalTagStatus.Superseded);
        finalSource.RedirectToId.Should().Be(target.Id);
        finalSource.Revision.Should().Be(2);
        (await verified.CanonicalTagGovernanceProposals.CountAsync(item => item.SourceDefinitionId == source.Id)).Should().Be(1);

        ConfirmCanonicalTagMergeRequest Confirm(CanonicalTagMergeObservation proof, string id)
            => new(source.Id, target.Id, proof.SourceRevision, proof.TargetRevision, proof.ImpactSha256, id);
    }

    [DockerRequiredFact]
    public async Task Canonical_tag_merge_reports_historical_target_collisions_without_changing_bindings()
    {
        var factory = environment.GetFactory();
        var projectId = $"canonical-merge-history-{Guid.NewGuid():N}";
        CanonicalTagDefinition source;
        CanonicalTagDefinition target;
        Dictionary<Guid, (string Status, string EvidenceRef)> originalBindings;
        using (var setup = factory.Services.CreateScope())
        {
            var actor = UseBootstrapActor(setup.ServiceProvider);
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            source = Definition("source");
            target = Definition("target");
            db.CanonicalTagDefinitions.AddRange(source, target);
            await db.SaveChangesAsync();

            CanonicalTagBinding[] bindings =
            [
                Binding(source, "removed", "Active"),
                Binding(source, "superseded", "Active"),
                Binding(source, "existing", "Active"),
                Binding(source, "new", "Active"),
                Binding(target, "removed", "Removed"),
                Binding(target, "superseded", "Superseded"),
                Binding(target, "existing", "Active")
            ];
            originalBindings = bindings.ToDictionary(binding => binding.Id, binding => (binding.Status, binding.EvidenceRef));
            db.CanonicalTagBindings.AddRange(bindings);
            await db.SaveChangesAsync();

            CanonicalTagDefinition Definition(string name) => new()
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = projectId,
                CanonicalName = name,
                NormalizedName = name,
                Revision = 1
            };
            CanonicalTagBinding Binding(CanonicalTagDefinition definition, string resourceId, string status) => new()
            {
                TenantId = definition.TenantId,
                OwnerUserId = definition.OwnerUserId,
                ProjectId = projectId,
                DefinitionId = definition.Id,
                ResourceType = "Skill",
                ResourceId = resourceId,
                Status = status,
                EvidenceRef = $"fixture:{definition.CanonicalName}:{resourceId}"
            };
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var routes = $"/api/canonical-tags/{projectId}";
        using var previewResponse = await client.GetAsync($"{routes}/merge-preview?sourceId={source.Id:D}&targetId={target.Id:D}");
        previewResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = (await previewResponse.Content.ReadFromJsonAsync<CanonicalTagMergePreview>())!;
        preview.AffectedBindings.Should().Be(4);
        preview.ConflictingBindings.Should().Be(1);
        preview.BlockingHistoricalBindings.Should().Be(2);

        using var applyResponse = await client.PostAsJsonAsync($"{routes}/merge",
            new { SourceId = source.Id, TargetId = target.Id, ExpectedSourceRevision = source.Revision });
        applyResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var conflict = await applyResponse.Content.ReadFromJsonAsync<JsonElement>();
        conflict.GetProperty("code").GetString().Should().Be("HistoricalTargetBindingConflict");
        conflict.GetProperty("blockingBindings").GetInt32().Should().Be(preview.BlockingHistoricalBindings);

        using var verification = factory.Services.CreateScope();
        var readback = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var definitions = await readback.CanonicalTagDefinitions.AsNoTracking()
            .Where(definition => definition.Id == source.Id || definition.Id == target.Id).ToArrayAsync();
        definitions.Should().HaveCount(2).And.OnlyContain(definition =>
            definition.Revision == 1 && definition.Status == CanonicalTagStatus.Active && definition.RedirectToId == null);
        var finalBindings = await readback.CanonicalTagBindings.AsNoTracking()
            .Where(binding => binding.DefinitionId == source.Id || binding.DefinitionId == target.Id).ToArrayAsync();
        finalBindings.ToDictionary(binding => binding.Id, binding => (binding.Status, binding.EvidenceRef))
            .Should().BeEquivalentTo(originalBindings);
        (await readback.CanonicalTagAliases.AnyAsync(alias => alias.DefinitionId == target.Id)).Should().BeFalse();
        (await readback.CanonicalTagGovernanceProposals.AnyAsync(proposal => proposal.SourceDefinitionId == source.Id)).Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Canonical_tag_telemetry_aggregates_quality_merge_split_and_query_redaction_are_governed()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var actor = UseBootstrapActor(scope.ServiceProvider);
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ICanonicalTagGovernanceService>();
        var projectId = "wave-3-tags-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var source = new CanonicalTagDefinition { TenantId = actor.TenantId, OwnerUserId = actor.UserId, ProjectId = projectId, CanonicalName = "Database", NormalizedName = "database", Description = "", CreatedAt = now, UpdatedAt = now };
        var target = new CanonicalTagDefinition { TenantId = actor.TenantId, OwnerUserId = actor.UserId, ProjectId = projectId, CanonicalName = "PostgreSQL", NormalizedName = "postgresql", Description = "", CreatedAt = now, UpdatedAt = now };
        db.CanonicalTagDefinitions.AddRange(source, target);
        for (var index = 0; index < 2100; index++)
        {
            db.CanonicalTagDefinitions.Add(new CanonicalTagDefinition { TenantId = actor.TenantId, OwnerUserId = actor.UserId, ProjectId = projectId, CanonicalName = "scale-" + index, NormalizedName = "scale-" + index, Description = "", CreatedAt = now, UpdatedAt = now });
        }
        await db.SaveChangesAsync();
        db.CanonicalTagBindings.Add(new CanonicalTagBinding { TenantId = actor.TenantId, OwnerUserId = actor.UserId, DefinitionId = source.Id, ProjectId = projectId, ResourceType = "File", ResourceId = "file-1", Source = "Manual", Confidence = 1m, Status = "Active", CreatedAt = now });
        await db.SaveChangesAsync();

        const string sensitiveQuery = "customer secret query must not persist";
        const string telemetryEndpoint = "/api/canonical-tags/telemetry";
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var impression = new RecordTagTelemetryRequest(source.Id, projectId, CanonicalTagTelemetryKind.SearchImpression,
            CanonicalTagReasonCodes.SearchCandidateShown, sensitiveQuery, "File", "Agent");
        using var recorded = await client.PostAsJsonAsync(telemetryEndpoint, impression with { ResultCount = 0, Locale = "zh-tw" });
        recorded.StatusCode.Should().Be(HttpStatusCode.NoContent);
        foreach (var invalid in new[]
        {
            impression with { ResultCount = -1 },
            impression with { Locale = sensitiveQuery },
            impression with { Locale = new string('a', 65) }
        })
        {
            using var rejected = await client.PostAsJsonAsync(telemetryEndpoint, invalid);
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var payload = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
            payload.RootElement.GetProperty("code").GetString().Should().Be("InvalidCanonicalTagTelemetryMetadata");
        }

        var recordedAt = await db.CanonicalTagDefinitions.AsNoTracking().Where(x => x.Id == source.Id)
            .Select(x => x.LastUsedAt).SingleAsync();
        var foreignTenant = new Tenant { Slug = $"telemetry-{Guid.NewGuid():N}", DisplayName = "Synthetic telemetry tenant" };
        var foreignOwner = new TenantUser
        {
            TenantId = foreignTenant.Id,
            Tenant = foreignTenant,
            Username = "foreign-owner",
            Role = TenantUserRole.Owner
        };
        var otherAdmin = new TenantUser
        {
            TenantId = actor.TenantId!.Value,
            Username = "telemetry-admin-" + Guid.NewGuid().ToString("N"),
            Role = TenantUserRole.Admin
        };
        db.Tenants.Add(foreignTenant);
        db.TenantUsers.AddRange(foreignOwner, otherAdmin);
        await db.SaveChangesAsync();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        foreach (var (accountTenant, accountId, allowedProject) in new[]
        {
            (foreignOwner.TenantId, foreignOwner.Id, projectId),
            (otherAdmin.TenantId, otherAdmin.Id, projectId),
            (actor.TenantId!.Value, actor.UserId!.Value, "telemetry-other-project")
        })
        {
            var token = await security.CreateTokenAsync(new(accountTenant, accountId, "Synthetic telemetry authorization",
                Scopes: [SecurityScopes.MemoryWrite], AllowedProjectIds: [allowedProject]), CancellationToken.None);
            using var request = new HttpRequestMessage(HttpMethod.Post, telemetryEndpoint)
            {
                Content = JsonContent.Create(impression with { ResultCount = 4, Locale = "en-US" })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
            using var denied = await client.SendAsync(request);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        (await db.CanonicalTagTelemetryEvents.CountAsync(x => x.DefinitionId == source.Id)).Should().Be(1);
        (await db.CanonicalTagDefinitions.AsNoTracking().Where(x => x.Id == source.Id)
            .Select(x => x.LastUsedAt).SingleAsync()).Should().Be(recordedAt);

        for (var index = 1; index < 25; index++)
        {
            await service.RecordAsync(impression, CancellationToken.None);
        }
        await service.RecordAsync(new(source.Id, projectId, CanonicalTagTelemetryKind.Selection, CanonicalTagReasonCodes.ResultSelected, sensitiveQuery, "File", "Agent"), CancellationToken.None);
        await service.RecordAsync(new(source.Id, projectId, CanonicalTagTelemetryKind.Rejection, CanonicalTagReasonCodes.UserRejected, sensitiveQuery, "File", "Agent"), CancellationToken.None);
        await service.RecordAsync(new(source.Id, projectId, CanonicalTagTelemetryKind.Mismatch, CanonicalTagReasonCodes.IntentMismatch, sensitiveQuery, "File", "Agent"), CancellationToken.None);
        await service.ReconcileAsync(projectId, DateOnly.FromDateTime(DateTime.UtcNow), CancellationToken.None);

        var telemetry = await db.CanonicalTagTelemetryEvents.AsNoTracking().Where(x => x.DefinitionId == source.Id).ToArrayAsync();
        telemetry.Should().HaveCount(28);
        telemetry.Should().OnlyContain(x => x.QueryHash.Length == 64);
        var observed = telemetry.Should().ContainSingle(x => x.ResultCount != null).Subject;
        observed.ResultCount.Should().Be(0);
        observed.Locale.Should().Be("zh-TW");
        telemetry.Should().ContainSingle(x => x.Locale != null);
        JsonSerializer.Serialize(telemetry).Should().NotContain(sensitiveQuery);
        var quality = (await service.GetQualityAsync(projectId, 7, 20, CancellationToken.None)).Single(x => x.DefinitionId == source.Id);
        quality.MeetsGovernanceThreshold.Should().BeTrue();
        quality.Signals.Should().Contain(CanonicalTagReasonCodes.HighImpressionLowSelection);

        var preview = await service.PreviewMergeAsync(projectId, source.Id, target.Id, CancellationToken.None);
        preview.AffectedBindings.Should().Be(1);
        await service.ApplyMergeAsync(projectId, source.Id, target.Id, source.Revision, CancellationToken.None);
        db.ChangeTracker.Clear();
        var redirected = await db.CanonicalTagDefinitions.SingleAsync(x => x.Id == source.Id);
        redirected.Status.Should().Be(CanonicalTagStatus.Superseded);
        redirected.RedirectToId.Should().Be(target.Id);
        (await db.CanonicalTagBindings.SingleAsync(x => x.DefinitionId == target.Id && x.ResourceId == "file-1")).Status.Should().Be("Active");

        var split = await service.PreviewSplitAsync(projectId, target.Id, ["file-1"], CancellationToken.None);
        split.CandidateResourceIds.Should().Equal("file-1");
        (await db.CanonicalTagGovernanceProposals.SingleAsync(x => x.Kind == CanonicalTagGovernanceProposalKind.Split && x.SourceDefinitionId == target.Id)).Status.Should().Be(CanonicalTagGovernanceProposalStatus.Pending);
    }

    private static async Task<Guid> UploadAsync(IManagedTransferService transfer, string projectId, byte[] content, string key)
    {
        var upload = await transfer.CreateUploadAsync(new(projectId, content.Length, "wave-3-test", key), CancellationToken.None);
        var result = await transfer.UploadChunkAsync(new(upload.SessionId, upload.Capability, upload.Revision, key + "-chunk", 0, content.ToArray(), Hash(content)), CancellationToken.None);
        await transfer.CompleteUploadAsync(upload.SessionId, upload.Capability, result.Revision, key + "-complete", CancellationToken.None);
        return upload.Object.ObjectId;
    }

    private static string Hash(string value) => Hash(System.Text.Encoding.UTF8.GetBytes(value));
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private static IManagedTransferService CreateTransfer(IServiceProvider services, MemoryDbContext db, string root)
    {
        var keys = new ManagedFileKeyAuthorityOptions { CurrentKeyId = "wave3-kek" };
        keys.Keys["wave3-kek"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return new ManagedTransferService(
            db,
            services.GetRequiredService<IRequestActorAccessor>(),
            services.GetRequiredService<IClock>(),
            new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions { Enabled = true, RootPath = root })),
            new AesGcmManagedFileKeyAuthority(Options.Create(keys)),
            services.GetRequiredService<IPlatformFoundationStore>(),
            Options.Create(new ManagedTransferOptions { ChunkBytes = 64 * 1024 }));
    }

    private static IManagedFileService CreateFileService(IServiceProvider services, MemoryDbContext db, IHighAssuranceApprovalVerifier approval)
        => new ManagedFileService(db, services.GetRequiredService<IRequestActorAccessor>(), services.GetRequiredService<IClock>(),
            services.GetRequiredService<IPlatformFoundationStore>(), approval);

    private static async Task<(Guid VersionId, long Revision, FileSecurityAssessment Report)> CreateQuarantinedFileAsync(
        IServiceProvider services, MemoryDbContext db, string root, string project)
    {
        var payload = QuarantineFixtureContent.ToArray();
        var objectId = await UploadAsync(CreateTransfer(services, db, root), project, payload, project + "-upload");
        var service = services.GetRequiredService<IManagedFileService>();
        var file = await service.CreateAsync(new(objectId, "quarantine-fixture.txt", "text/plain", "test", project + "-create", project),
            CancellationToken.None);
        var falsePositive = new ManagedFileContentScanner().Scan("EICAR-STANDARD-ANTIVIRUS-TEST-FILE"u8, "text/plain", "scanner-2", "policy-2");
        var report = falsePositive with { Findings = [falsePositive.Findings.Single() with { EvidenceHash = Hash(payload) }] };
        var quarantined = await service.ApplySecurityAssessmentAsync(file.FileVersionId!.Value, report, CancellationToken.None);
        quarantined.Classification.Should().Be(FileClassification.Quarantined);
        quarantined.FileAsset!.ProjectId.Should().Be(project);
        return (quarantined.Id, quarantined.ClassificationRevision, report);
    }

    private sealed class ScopedQuarantineApproval(Guid actorId, Guid fileVersionId, long expectedRevision) : IHighAssuranceApprovalVerifier
    {
        public string Reference { get; } = "test-external-approval";

        public Task<bool> VerifyAsync(string callerActorId, string approvalReference, string purpose, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expectedPurpose = $"quarantine-release:{fileVersionId:D}:{expectedRevision.ToString(CultureInfo.InvariantCulture)}";
            return Task.FromResult(callerActorId == actorId.ToString("D") && approvalReference == Reference && purpose == expectedPurpose);
        }
    }

    private static ContextHubRequestActor UseBootstrapActor(IServiceProvider services)
    {
        var dbContext = services.GetRequiredService<MemoryDbContext>();
        var user = dbContext.TenantUsers.Single(x => x.Username == "contract-test-admin");
        var actor = new ContextHubRequestActor(
            user.TenantId,
            user.Id,
            user.Username,
            user.Role,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage],
            [],
            IsAuthenticated: true);
        services.GetRequiredService<IRequestActorAccessor>().Current = actor;
        return actor;
    }
}
