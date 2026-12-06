using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Memory.IntegrationTests;

public sealed class ManagedStorageWorkflowTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Revocation_uses_the_current_revision_and_rewrap_denies_a_durable_claim()
    {
        var ct = CancellationToken.None;
        var services = environment.GetFactory().Services;
        await using var originalScope = services.CreateAsyncScope();
        await using var otherScope = services.CreateAsyncScope();
        UseBootstrapActor(originalScope.ServiceProvider);
        UseBootstrapActor(otherScope.ServiceProvider);
        var db = originalScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var otherDb = otherScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var settings = new ManagedFileKeyAuthorityOptions
        {
            CurrentKeyId = "fence-old",
            Keys =
            {
                ["fence-old"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ["fence-new"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            }
        };
        var authority = new AesGcmManagedFileKeyAuthority(Options.Create(settings));
        var store = new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions()));
        var original = CreateService(originalScope.ServiceProvider);
        var other = CreateService(otherScope.ServiceProvider);
        var upload = await original.CreateUploadAsync(new CreateManagedUploadRequest(
            "managed-storage-write-fences", 1, "isolate transfer write fences", Guid.NewGuid().ToString("N")), ct);
        var objectId = upload.Object.ObjectId;

        // A stale tracked row must not replace a revision already committed by another actor.
        await other.RevokeAsync(upload.SessionId, ct);
        await original.RevokeAsync(upload.SessionId, ct);
        var session = await otherDb.ManagedTransferSessions.AsNoTracking().SingleAsync(x => x.Id == upload.SessionId, ct);
        session.Revision.Should().Be(upload.Revision + 2);
        session.State.Should().Be(ManagedTransferSessionState.Revoked);

        var claim = new ManagedObjectReclaimClaim
        {
            ManagedObjectId = objectId,
            ClaimId = Guid.NewGuid(),
            Kind = ManagedObjectReclaimKind.StagedExpiry,
            EncryptionGeneration = upload.Object.Generation,
            CreatedAt = clock.UtcNow,
            UpdatedAt = clock.UtcNow
        };
        otherDb.ManagedObjectReclaimClaims.Add(claim);
        await otherDb.SaveChangesAsync(ct);
        settings.CurrentKeyId = "fence-new";
        await FluentActions.Awaiting(() => original.RewrapObjectKeyAsync(objectId, ct))
            .Should().ThrowAsync<KeyNotFoundException>().WithMessage("Managed object was not found.");
        (await otherDb.ManagedObjects.AsNoTracking().SingleAsync(x => x.Id == objectId, ct)).KeyId.Should().Be("fence-old");

        otherDb.ManagedObjectReclaimClaims.Remove(claim);
        await otherDb.SaveChangesAsync(ct);
        await original.RewrapObjectKeyAsync(objectId, ct);
        (await db.ManagedObjects.AsNoTracking().SingleAsync(x => x.Id == objectId, ct)).KeyId.Should().Be("fence-new");

        ManagedTransferService CreateService(IServiceProvider provider) => new(
            provider.GetRequiredService<MemoryDbContext>(), provider.GetRequiredService<IRequestActorAccessor>(),
            clock, store, authority, provider.GetRequiredService<IPlatformFoundationStore>(), Options.Create(new ManagedTransferOptions()));
    }

    [DockerRequiredFact]
    public async Task Encrypted_chunk_upload_range_download_rewrap_and_tamper_paths_should_fail_closed()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var actor = UseBootstrapActor(scope.ServiceProvider);
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var root = Path.Combine(FindRepositoryRoot(), ".agent", "local", "managed-storage-tests", Guid.NewGuid().ToString("N"));
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var keySettings = new ManagedFileKeyAuthorityOptions
        {
            CurrentKeyId = "kek-old",
            Keys =
            {
                ["kek-old"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ["kek-new"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            }
        };
        var transferSettings = new ManagedTransferOptions { ChunkBytes = 64 * 1024, MaxRangeBytes = 256 * 1024 };
        var store = new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions { Enabled = true, RootPath = root }));
        var authority = new AesGcmManagedFileKeyAuthority(Options.Create(keySettings));
        var service = new ManagedTransferService(
            db,
            scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>(),
            clock,
            store,
            authority,
            scope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>(),
            Options.Create(transferSettings));
        try
        {
            var original = RandomNumberGenerator.GetBytes(150_123);
            var upload = await service.CreateUploadAsync(new CreateManagedUploadRequest(
                "managed-storage-test",
                original.Length,
                "integration-test",
                Guid.NewGuid().ToString("N"),
                AgentId: "agent-neutral-test"), CancellationToken.None);

            long revision = upload.Revision;
            for (var index = 0; index < 3; index++)
            {
                var offset = index * transferSettings.NormalizedChunkBytes;
                var length = Math.Min(transferSettings.NormalizedChunkBytes, original.Length - offset);
                var chunk = original.AsSpan(offset, length).ToArray();
                var checksum = Convert.ToHexString(SHA256.HashData(chunk)).ToLowerInvariant();
                var result = await service.UploadChunkAsync(new ManagedChunkWriteRequest(
                    upload.SessionId, upload.Capability, revision, $"chunk-{index}", index, chunk, checksum), CancellationToken.None);
                revision = result.Revision;
            }

            var stale = () => service.UploadChunkAsync(new ManagedChunkWriteRequest(
                upload.SessionId, upload.Capability, 1, "stale-replay", 0, new byte[transferSettings.NormalizedChunkBytes], new string('0', 64)), CancellationToken.None);
            await stale.Should().ThrowAsync<UnauthorizedAccessException>();
            var foreign = () => service.CompleteUploadAsync(upload.SessionId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), revision, "foreign", CancellationToken.None);
            await foreign.Should().ThrowAsync<UnauthorizedAccessException>();
            var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
            actorAccessor.Current = actor with { TenantId = Guid.NewGuid(), UserId = Guid.NewGuid() };
            var foreignTenant = () => service.CompleteUploadAsync(upload.SessionId, upload.Capability, revision, "foreign-tenant", CancellationToken.None);
            await foreignTenant.Should().ThrowAsync<UnauthorizedAccessException>();
            actorAccessor.Current = actor;

            var statusRequest = new ManagedUploadStatusRequest(upload.SessionId, upload.Capability);
            var priorStatus = await service.GetUploadStatusAsync(statusRequest, CancellationToken.None);
            var transferReceipts = db.ManagedTransferOperationRecords.Where(item => item.SessionId == upload.SessionId);
            var priorReceiptCount = await transferReceipts.CountAsync();
            var persistedParts = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            actorAccessor.Current = actor with { UserId = Guid.NewGuid(), Role = TenantUserRole.Admin };
            try
            {
                await FluentActions.Awaiting(() => service.GetUploadStatusAsync(statusRequest, CancellationToken.None))
                    .Should().ThrowExactlyAsync<UnauthorizedAccessException>();
                var retryChunk = original[..transferSettings.NormalizedChunkBytes];
                var retryHash = Convert.ToHexString(SHA256.HashData(retryChunk)).ToLowerInvariant();
                await FluentActions.Awaiting(() => service.UploadChunkAsync(
                        new(upload.SessionId, upload.Capability, upload.Revision, "chunk-0", 0, retryChunk, retryHash), CancellationToken.None))
                    .Should().ThrowExactlyAsync<UnauthorizedAccessException>();
                await FluentActions.Awaiting(() => service.CompleteUploadAsync(
                        upload.SessionId, upload.Capability, revision, "complete", CancellationToken.None))
                    .Should().ThrowExactlyAsync<UnauthorizedAccessException>();
            }
            finally
            {
                actorAccessor.Current = actor;
            }
            (await service.GetUploadStatusAsync(statusRequest, CancellationToken.None)).Should().BeEquivalentTo(priorStatus);
            (await transferReceipts.CountAsync()).Should().Be(priorReceiptCount);
            Directory.GetFiles(root, "*", SearchOption.AllDirectories).Should().BeEquivalentTo(persistedParts);

            var complete = () => service.CompleteUploadAsync(upload.SessionId, upload.Capability, revision, "complete", CancellationToken.None);
            async Task AssertUploadUnchangedAsync()
            {
                (await db.ManagedObjects.AsNoTracking().SingleAsync(x => x.Id == upload.Object.ObjectId)).State.Should().Be(ManagedObjectState.Staged);
                var current = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(x => x.Id == upload.SessionId);
                current.State.Should().Be(ManagedTransferSessionState.Active);
                current.Revision.Should().Be(revision);
                (await db.ManagedTransferOperationRecords.AnyAsync(x => x.SessionId == upload.SessionId && x.RequestId == "complete")).Should().BeFalse();
            }

            var detachedRoot = root + ".detached";
            Directory.Move(root, detachedRoot);
            try
            {
                await complete.Should().ThrowAsync<ManagedObjectReadUnavailableException>();
            }
            finally
            {
                Directory.Move(detachedRoot, root);
            }
            await AssertUploadUnchangedAsync();

            var staged = await db.ManagedObjects.AsNoTracking().Include(x => x.Chunks).SingleAsync(x => x.Id == upload.Object.ObjectId);
            var chunkToHide = staged.Chunks.Single(x => x.ChunkIndex == 0);
            var chunkPath = Path.Combine(root, staged.StorageId[..2], staged.StorageId, $"{chunkToHide.ChunkIndex:D10}.{chunkToHide.Id:N}.bin");
            var hiddenChunk = chunkPath + ".hidden";
            File.Move(chunkPath, hiddenChunk);
            try
            {
                var missing = await complete.Should().ThrowAsync<ManagedObjectContentMissingException>();
                missing.Which.FileName.Should().BeNull();
            }
            finally
            {
                File.Move(hiddenChunk, chunkPath);
            }
            await AssertUploadUnchangedAsync();

            var savedCiphertext = await File.ReadAllBytesAsync(chunkPath);
            var incorrectCiphertext = savedCiphertext.ToArray();
            incorrectCiphertext[0] ^= 1;
            await File.WriteAllBytesAsync(chunkPath, incorrectCiphertext);
            try
            {
                await complete.Should().ThrowExactlyAsync<ManagedObjectContentIntegrityException>();
            }
            finally
            {
                await File.WriteAllBytesAsync(chunkPath, savedCiphertext);
            }
            await AssertUploadUnchangedAsync();

            var completed = await service.CompleteUploadAsync(upload.SessionId, upload.Capability, revision, "complete", CancellationToken.None);
            var replayedCompletion = await service.CompleteUploadAsync(upload.SessionId, upload.Capability, revision, "complete", CancellationToken.None);
            replayedCompletion.Should().Be(completed with { Replayed = true });
            (await db.ManagedTransferOperationRecords.CountAsync(x => x.SessionId == upload.SessionId && x.RequestId == "complete")).Should().Be(1);

            var firstChunk = original.AsSpan(0, transferSettings.NormalizedChunkBytes).ToArray();
            var firstHash = Convert.ToHexString(SHA256.HashData(firstChunk)).ToLowerInvariant();
            var firstRequest = new ManagedChunkWriteRequest(
                upload.SessionId, upload.Capability, upload.Revision, "chunk-0", 0, firstChunk, firstHash);
            var replayedChunk = await service.UploadChunkAsync(firstRequest, CancellationToken.None);
            replayedChunk.Should().Be(new ManagedTransferMutationResult(
                upload.SessionId, upload.Revision + 1, transferSettings.NormalizedChunkBytes, true));

            var alteredChunk = original.AsSpan(0, transferSettings.NormalizedChunkBytes).ToArray();
            alteredChunk[0] ^= 1;
            var alteredHash = Convert.ToHexString(SHA256.HashData(alteredChunk)).ToLowerInvariant();
            var alteredReplay = () => service.UploadChunkAsync(
                firstRequest with { Plaintext = alteredChunk, PlaintextSha256 = alteredHash }, CancellationToken.None);
            await alteredReplay.Should().ThrowAsync<UnauthorizedAccessException>();
            var newCompletion = () => service.CompleteUploadAsync(
                upload.SessionId, upload.Capability, completed.Revision, "new-completion", CancellationToken.None);
            await newCompletion.Should().ThrowAsync<UnauthorizedAccessException>();
            (await db.ManagedTransferOperationRecords.CountAsync(x => x.SessionId == upload.SessionId)).Should().Be(5);
            var persisted = await db.ManagedObjects.Include(x => x.Chunks).SingleAsync(x => x.Id == upload.Object.ObjectId);
            persisted.State.Should().Be(ManagedObjectState.Ready);
            persisted.Chunks.Select(x => Convert.ToHexString(x.Nonce)).Should().OnlyHaveUniqueItems();
            persisted.WrappedDek.Should().NotEqual(original.AsSpan(0, 32).ToArray());
            var storedChunks = persisted.Chunks.OrderBy(chunk => chunk.ChunkIndex).ToArray();
            storedChunks.Select(chunk => chunk.ChunkIndex).Should().Equal(0, 1, 2);
            var ciphertextPaths = storedChunks.Select(chunk => Path.Combine(root, persisted.StorageId[..2], persisted.StorageId,
                $"{chunk.ChunkIndex:D10}.{chunk.Id:N}.bin")).ToArray();
            Directory.GetFiles(root, "*", SearchOption.AllDirectories).Should().BeEquivalentTo(ciphertextPaths);
            var ciphertexts = new byte[storedChunks.Length][];
            foreach (var chunk in storedChunks)
            {
                var ciphertext = await File.ReadAllBytesAsync(ciphertextPaths[chunk.ChunkIndex]);
                ciphertext.Should().HaveCount(chunk.CiphertextLength);
                Convert.ToHexStringLower(SHA256.HashData(ciphertext)).Should().Be(chunk.CiphertextSha256);
                ciphertext.Should().NotEqual(original.AsSpan((int)chunk.PlaintextOffset, chunk.PlaintextLength).ToArray());
                ciphertexts[chunk.ChunkIndex] = ciphertext;
            }

            var source = storedChunks[0];
            var target = storedChunks[1];
            target.PlaintextLength.Should().Be(source.PlaintextLength);
            target.CiphertextLength.Should().Be(source.CiphertextLength);
            var sourceEnvelope = (Nonce: source.Nonce.ToArray(), AuthenticationTag: source.AuthenticationTag.ToArray(),
                source.CiphertextSha256, source.PlaintextSha256);
            var targetEnvelope = (target.Nonce.ToArray(), target.AuthenticationTag.ToArray(), target.CiphertextSha256, target.PlaintextSha256);
            var swappedDownload = await service.CreateDownloadAsync(new CreateManagedDownloadRequest(
                persisted.ProjectId, persisted.Id, "aad-swap", Guid.NewGuid().ToString("N")), CancellationToken.None);
            var targetRead = new ManagedRangeReadRequest(swappedDownload.SessionId, swappedDownload.Capability,
                swappedDownload.Revision, "range-aad-swap", target.PlaintextOffset, target.PlaintextLength);
            var swapReceipts = db.ManagedTransferOperationRecords.AsNoTracking()
                .Where(record => record.SessionId == swappedDownload.SessionId && record.RequestId == targetRead.RequestId);
            async Task CopyChunkMetadataAsync(
                Guid chunkId, (byte[] Nonce, byte[] AuthenticationTag, string CiphertextSha256, string PlaintextSha256) envelope)
            {
                var changed = await db.ManagedObjectChunks.Where(chunk => chunk.Id == chunkId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(chunk => chunk.Nonce, envelope.Nonce)
                        .SetProperty(chunk => chunk.AuthenticationTag, envelope.AuthenticationTag)
                        .SetProperty(chunk => chunk.CiphertextSha256, envelope.CiphertextSha256)
                        .SetProperty(chunk => chunk.PlaintextSha256, envelope.PlaintextSha256));
                changed.Should().Be(1);
            }

            await using (var swap = await db.Database.BeginTransactionAsync())
            {
                try
                {
                    // Free the source nonce, move it to the target, then reuse the vacated target nonce.
                    var temporaryNonce = RandomNumberGenerator.GetBytes(source.Nonce.Length);
                    (await db.ManagedObjectChunks.Where(chunk => chunk.Id == source.Id)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(chunk => chunk.Nonce, temporaryNonce))).Should().Be(1);
                    await CopyChunkMetadataAsync(target.Id, sourceEnvelope);
                    await CopyChunkMetadataAsync(source.Id, targetEnvelope);
                    await File.WriteAllBytesAsync(ciphertextPaths[source.ChunkIndex], ciphertexts[target.ChunkIndex]);
                    await File.WriteAllBytesAsync(ciphertextPaths[target.ChunkIndex], ciphertexts[source.ChunkIndex]);

                    var swappedTarget = await db.ManagedObjectChunks.AsNoTracking().SingleAsync(chunk => chunk.Id == target.Id);
                    swappedTarget.ChunkIndex.Should().Be(target.ChunkIndex);
                    swappedTarget.Nonce.Should().Equal(sourceEnvelope.Nonce);
                    swappedTarget.AuthenticationTag.Should().Equal(sourceEnvelope.AuthenticationTag);
                    var swappedCiphertext = await File.ReadAllBytesAsync(ciphertextPaths[target.ChunkIndex]);
                    Convert.ToHexStringLower(SHA256.HashData(swappedCiphertext)).Should().Be(swappedTarget.CiphertextSha256);

                    await using var rejectedOutput = new MemoryStream();
                    var readSwappedTarget = () => service.CopyRangeAsync(targetRead, rejectedOutput, CancellationToken.None);
                    await readSwappedTarget.Should().ThrowExactlyAsync<ManagedObjectContentIntegrityException>();
                    rejectedOutput.Length.Should().Be(0);
                    (await swapReceipts.AnyAsync()).Should().BeFalse();
                }
                finally
                {
                    await swap.RollbackAsync();
                    await File.WriteAllBytesAsync(ciphertextPaths[source.ChunkIndex], ciphertexts[source.ChunkIndex]);
                    await File.WriteAllBytesAsync(ciphertextPaths[target.ChunkIndex], ciphertexts[target.ChunkIndex]);
                    db.ChangeTracker.Clear();
                }
            }

            await using var restoredOutput = new MemoryStream();
            (await service.CopyRangeAsync(targetRead, restoredOutput, CancellationToken.None)).Should().Be(target.PlaintextLength);
            restoredOutput.ToArray().Should().Equal(original.AsSpan((int)target.PlaintextOffset, target.PlaintextLength).ToArray());
            (await swapReceipts.CountAsync()).Should().Be(1);

            var download = await service.CreateDownloadAsync(new CreateManagedDownloadRequest(
                persisted.ProjectId, persisted.Id, "range-test", Guid.NewGuid().ToString("N"), AgentId: "another-agent"), CancellationToken.None);
            await using var output = new MemoryStream();
            var copied = await service.CopyRangeAsync(new ManagedRangeReadRequest(
                download.SessionId, download.Capability, download.Revision, "range-1", 60_000, 80_000), output, CancellationToken.None);
            copied.Should().Be(80_000);
            output.ToArray().Should().Equal(original.AsSpan(60_000, 80_000).ToArray());

            keySettings.CurrentKeyId = "kek-new";
            await service.RewrapObjectKeyAsync(persisted.Id, CancellationToken.None);
            db.ChangeTracker.Clear();
            (await db.ManagedObjects.SingleAsync(x => x.Id == persisted.Id)).KeyId.Should().Be("kek-new");
            var afterRotation = await service.CreateDownloadAsync(new CreateManagedDownloadRequest(
                persisted.ProjectId, persisted.Id, "post-rotation", Guid.NewGuid().ToString("N")), CancellationToken.None);
            await using var rotatedOutput = new MemoryStream();
            await service.CopyRangeAsync(new ManagedRangeReadRequest(
                afterRotation.SessionId, afterRotation.Capability, afterRotation.Revision, "range-rotation", 0, 1024), rotatedOutput, CancellationToken.None);
            rotatedOutput.ToArray().Should().Equal(original.AsSpan(0, 1024).ToArray());

            ciphertexts[0][0] ^= 0x80;
            await File.WriteAllBytesAsync(ciphertextPaths[0], ciphertexts[0]);
            var tampered = await service.CreateDownloadAsync(new CreateManagedDownloadRequest(
                persisted.ProjectId, persisted.Id, "tamper", Guid.NewGuid().ToString("N")), CancellationToken.None);
            await using var sink = new MemoryStream();
            var tamperRead = () => service.CopyRangeAsync(new ManagedRangeReadRequest(
                tampered.SessionId, tampered.Capability, tampered.Revision, "range-tamper", 0, 1024), sink, CancellationToken.None);
            await tamperRead.Should().ThrowExactlyAsync<ManagedObjectContentIntegrityException>();

            transferSettings.MaxBytesPerSecond = 64 * 1024;
            var rateLimited = await service.CreateUploadAsync(new CreateManagedUploadRequest(
                persisted.ProjectId, 128 * 1024, "rate-limit", Guid.NewGuid().ToString("N")), CancellationToken.None);
            var rateChunk = RandomNumberGenerator.GetBytes(64 * 1024);
            var rateChecksum = Convert.ToHexString(SHA256.HashData(rateChunk)).ToLowerInvariant();
            var firstRateWrite = await service.UploadChunkAsync(new ManagedChunkWriteRequest(
                rateLimited.SessionId, rateLimited.Capability, rateLimited.Revision, "rate-1", 0, rateChunk, rateChecksum), CancellationToken.None);
            var secondRateChunk = RandomNumberGenerator.GetBytes(64 * 1024);
            var secondRateChecksum = Convert.ToHexString(SHA256.HashData(secondRateChunk)).ToLowerInvariant();
            var rateExceeded = () => service.UploadChunkAsync(new ManagedChunkWriteRequest(
                rateLimited.SessionId, rateLimited.Capability, firstRateWrite.Revision, "rate-2", 1, secondRateChunk.ToArray(), secondRateChecksum), CancellationToken.None);
            await rateExceeded.Should().ThrowAsync<InvalidOperationException>().WithMessage("*rate limit exceeded*");

            clock.UtcNow = clock.UtcNow.AddSeconds(2);
            await service.UploadChunkAsync(new ManagedChunkWriteRequest(
                rateLimited.SessionId, rateLimited.Capability, firstRateWrite.Revision, "rate-2", 1, secondRateChunk, secondRateChecksum), CancellationToken.None);

            actor.Username.Should().NotContain("ChatGPT").And.NotContain("Codex").And.NotContain("Gemini");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Upload_completion_pages_chunk_metadata_and_replays_without_reading_chunks()
    {
        const int chunkBytes = 64 * 1024;
        const int chunksPerPage = 64;
        const string completionRequestId = "complete-paged-upload";
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        UseBootstrapActor(services);
        var db = services.GetRequiredService<MemoryDbContext>();
        var probe = new CompletionChunkQueryProbe();
        var dbOptions = new DbContextOptionsBuilder<MemoryDbContext>(services.GetRequiredService<DbContextOptions<MemoryDbContext>>())
            .AddInterceptors(probe).Options;
        await using var completionDb = new MemoryDbContext(dbOptions);
        var root = Path.Combine(FindRepositoryRoot(), ".agent", "local", "managed-storage-tests", Guid.NewGuid().ToString("N"));
        var detachedRoot = root + ".detached";
        var store = new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions { Enabled = true, RootPath = root }));
        var authority = new AesGcmManagedFileKeyAuthority(Options.Create(new ManagedFileKeyAuthorityOptions
        {
            CurrentKeyId = "completion-test",
            Keys = { ["completion-test"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
        }));
        var options = Options.Create(new ManagedTransferOptions { ChunkBytes = chunkBytes });
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var actor = services.GetRequiredService<IRequestActorAccessor>();
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        var uploader = new ManagedTransferService(db, actor, clock, store, authority, foundation, options);
        var completer = new ManagedTransferService(completionDb, actor, clock, store, authority, foundation, options);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        try
        {
            var original = RandomNumberGenerator.GetBytes(chunksPerPage * chunkBytes + 13);
            var expectedHash = Convert.ToHexStringLower(SHA256.HashData(original));
            var upload = await uploader.CreateUploadAsync(new CreateManagedUploadRequest(
                $"paged-completion-{Guid.NewGuid():N}", original.LongLength, "integration-test", "create-paged-upload"), ct);
            var revision = upload.Revision;
            for (var index = 0; index <= chunksPerPage; index++)
            {
                var offset = index * chunkBytes;
                var bytes = original.AsMemory(offset, Math.Min(chunkBytes, original.Length - offset)).ToArray();
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var written = await uploader.UploadChunkAsync(new ManagedChunkWriteRequest(
                    upload.SessionId, upload.Capability, revision, $"chunk-{index}", index, bytes, hash), ct);
                revision = written.Revision;
                db.ChangeTracker.Clear();
            }

            var objectId = upload.Object.ObjectId;
            var storageId = await db.ManagedObjects.Where(item => item.Id == objectId).Select(item => item.StorageId).SingleAsync(ct);
            var lastChunk = await db.ManagedObjectChunks.AsNoTracking().SingleAsync(
                chunk => chunk.ManagedObjectId == objectId && chunk.ChunkIndex == chunksPerPage, ct);
            var chunkPath = Path.Combine(root, storageId[..2], storageId, $"{lastChunk.ChunkIndex:D10}.{lastChunk.Id:N}.bin");
            var ciphertext = await File.ReadAllBytesAsync(chunkPath, ct);
            var receipts = db.ManagedTransferOperationRecords.AsNoTracking()
                .Where(entry => entry.SessionId == upload.SessionId && entry.RequestId == completionRequestId);
            var complete = () => completer.CompleteUploadAsync(upload.SessionId, upload.Capability, revision, completionRequestId, ct);

            await File.WriteAllBytesAsync(chunkPath, ciphertext[..^1], ct);
            await complete.Should().ThrowExactlyAsync<ManagedObjectContentIntegrityException>();

            var failedObject = await db.ManagedObjects.AsNoTracking().SingleAsync(item => item.Id == objectId, ct);
            failedObject.State.Should().Be(ManagedObjectState.Staged);
            failedObject.PlaintextSha256.Should().BeNull();
            var failedSession = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(item => item.Id == upload.SessionId, ct);
            failedSession.State.Should().Be(ManagedTransferSessionState.Active);
            failedSession.Revision.Should().Be(revision);
            failedSession.UsedBytes.Should().Be(original.LongLength);
            (await receipts.AnyAsync(ct)).Should().BeFalse();

            await File.WriteAllBytesAsync(chunkPath, ciphertext, ct);
            probe.Queries.Clear();
            var completed = await complete();
            completed.Should().Be(new ManagedTransferMutationResult(upload.SessionId, revision + 1, 0, false));
            var pages = probe.Queries.Where(query => !query.Sql.Contains("count(", StringComparison.OrdinalIgnoreCase)).ToArray();
            pages.Should().HaveCount(2);
            foreach (var page in pages)
            {
                page.Sql.Should().Contain("ORDER BY").And.Contain("chunk_index >=").And.Contain("LIMIT ");
                var limit = page.Sql[(page.Sql.LastIndexOf("LIMIT ", StringComparison.Ordinal) + "LIMIT ".Length)..].Trim();
                (int.TryParse(limit, out var literalLimit) ? literalLimit : page.IntegerParameters[limit.TrimStart('@')])
                    .Should().Be(chunksPerPage);
            }
            pages[0].IntegerParameters.Values.Should().Contain(0);
            pages[1].IntegerParameters.Values.Should().Contain(chunksPerPage);
            var ready = await db.ManagedObjects.AsNoTracking().SingleAsync(item => item.Id == objectId, ct);
            ready.State.Should().Be(ManagedObjectState.Ready);
            ready.PlaintextSha256.Should().Be(expectedHash);
            var completedSession = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(item => item.Id == upload.SessionId, ct);
            completedSession.State.Should().Be(ManagedTransferSessionState.Completed);
            completedSession.Revision.Should().Be(completed.Revision);

            completionDb.ChangeTracker.Clear();
            probe.Queries.Clear();
            Directory.Move(root, detachedRoot);
            try
            {
                var replay = await complete();
                replay.Should().Be(completed with { Replayed = true });
                probe.Queries.Should().BeEmpty();
            }
            finally
            {
                Directory.Move(detachedRoot, root);
            }

            (await receipts.CountAsync(ct)).Should().Be(1);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Upload_completion_waits_beyond_the_database_timeout_and_cancellation_leaves_no_receipt()
    {
        const string requestId = "complete-while-locked";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var cancelFirst = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var ct = deadline.Token;
        var services = environment.GetFactory().Services;
        await using var scope = services.CreateAsyncScope();
        var scopedServices = scope.ServiceProvider;
        UseBootstrapActor(scopedServices);
        var db = scopedServices.GetRequiredService<MemoryDbContext>();
        var root = Path.Combine(FindRepositoryRoot(), ".agent", "local", "managed-storage-tests", Guid.NewGuid().ToString("N"));
        var store = new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions { Enabled = true, RootPath = root }));
        var authority = new AesGcmManagedFileKeyAuthority(Options.Create(new ManagedFileKeyAuthorityOptions
        {
            CurrentKeyId = "completion-wait-test",
            Keys = { ["completion-wait-test"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
        }));
        var actor = scopedServices.GetRequiredService<IRequestActorAccessor>();
        var foundation = scopedServices.GetRequiredService<IPlatformFoundationStore>();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var transferOptions = Options.Create(new ManagedTransferOptions());
        ManagedTransferService Transfer(MemoryDbContext context) => new(context, actor, clock, store, authority, foundation, transferOptions);

        MemoryDbContext CreateWaiter(CompletionLockAttemptProbe probe)
        {
            var options = new DbContextOptionsBuilder<MemoryDbContext>(scopedServices.GetRequiredService<DbContextOptions<MemoryDbContext>>())
                .AddInterceptors(probe).Options;
            var waiter = new MemoryDbContext(options);
            waiter.Database.SetCommandTimeout(1);
            return waiter;
        }

        try
        {
            var uploader = Transfer(db);
            var bytes = RandomNumberGenerator.GetBytes(17);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var upload = await uploader.CreateUploadAsync(new CreateManagedUploadRequest(
                $"completion-wait-{Guid.NewGuid():N}", bytes.LongLength, "integration-test", "create"), ct);
            var chunk = await uploader.UploadChunkAsync(new ManagedChunkWriteRequest(
                upload.SessionId, upload.Capability, upload.Revision, "chunk", 0, bytes, hash), ct);
            var lockKey = ManagedTransferService.SessionLockKey(upload.SessionId);
            var firstProbe = new CompletionLockAttemptProbe(lockKey);
            var retryProbe = new CompletionLockAttemptProbe(lockKey);
            await using var firstDb = CreateWaiter(firstProbe);
            await using var retryDb = CreateWaiter(retryProbe);
            var retryService = Transfer(retryDb);
            var receipts = db.ManagedTransferOperationRecords.AsNoTracking()
                .Where(operation => operation.SessionId == upload.SessionId && operation.RequestId == requestId);
            Task<ManagedTransferMutationResult>? first = null;
            Task<ManagedTransferMutationResult>? retry = null;
            try
            {
                await using var holder = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                await db.AcquireTransactionLockAsync(lockKey, ct);
                first = Transfer(firstDb).CompleteUploadAsync(upload.SessionId, upload.Capability, chunk.Revision, requestId, cancelFirst.Token);
                retry = retryService.CompleteUploadAsync(upload.SessionId, upload.Capability, chunk.Revision, requestId, ct);
                var bothAttempted = Task.WhenAll(firstProbe.Entered.Task, retryProbe.Entered.Task);
                (await Task.WhenAny(first, retry, bothAttempted).WaitAsync(ct)).Should().BeSameAs(bothAttempted);
                var holdPastCommandTimeout = Task.Delay(TimeSpan.FromSeconds(2), ct);
                (await Task.WhenAny(first, retry, holdPastCommandTimeout)).Should().BeSameAs(holdPastCommandTimeout);
                await holdPastCommandTimeout;

                await cancelFirst.CancelAsync();
                Func<Task> waitForFirst = () => first.WaitAsync(ct);
                await waitForFirst.Should().ThrowAsync<OperationCanceledException>();
                ct.IsCancellationRequested.Should().BeFalse();
                retry.IsCompleted.Should().BeFalse();
                (await receipts.AnyAsync(ct)).Should().BeFalse();
                var staged = await db.ManagedObjects.AsNoTracking().SingleAsync(item => item.Id == upload.Object.ObjectId, ct);
                staged.State.Should().Be(ManagedObjectState.Staged);
                staged.PlaintextSha256.Should().BeNull();
                var active = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(item => item.Id == upload.SessionId, ct);
                active.State.Should().Be(ManagedTransferSessionState.Active);
                active.Revision.Should().Be(chunk.Revision);

                await holder.CommitAsync(ct);
                var completed = await retry.WaitAsync(ct);
                completed.Should().Be(new ManagedTransferMutationResult(upload.SessionId, chunk.Revision + 1, 0, false));
                var replay = await retryService.CompleteUploadAsync(upload.SessionId, upload.Capability, chunk.Revision, requestId, ct);
                replay.Should().Be(completed with { Replayed = true });
                (await receipts.CountAsync(ct)).Should().Be(1);
            }
            finally
            {
                await deadline.CancelAsync();
                if (first is not null) await Record.ExceptionAsync(() => first);
                if (retry is not null) await Record.ExceptionAsync(() => retry);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DockerRequiredFact]
    public Task Concurrent_exact_retries_commit_once_and_multichunk_ranges_preserve_content()
        => VerifyTransferAsync(32L * 1024 * 1024 + 13, 1024 * 1024, TimeSpan.FromMinutes(2));

    [MultiGibStorageFact]
    public Task Multi_gib_upload_resumes_across_scopes_and_download_matches_full_digest()
        => VerifyTransferAsync(2L * 1024 * 1024 * 1024 + 17, 4 * 1024 * 1024, TimeSpan.FromMinutes(25));

    private async Task VerifyTransferAsync(long totalBytes, int chunkBytes, TimeSpan timeoutAfter)
    {
        var factory = environment.GetFactory();
        using var first = factory.Services.CreateScope();
        using var second = factory.Services.CreateScope();
        UseBootstrapActor(first.ServiceProvider);
        UseBootstrapActor(second.ServiceProvider);
        var db = first.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var secondDb = second.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var root = Path.Combine(FindRepositoryRoot(), ".agent", "local", "managed-storage-tests", Guid.NewGuid().ToString("N"));
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var settings = new ManagedTransferOptions
        {
            ChunkBytes = chunkBytes,
            MaxRangeBytes = 4 * chunkBytes
        };
        var store = new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions
        {
            Enabled = true,
            RootPath = root
        }));
        var authority = new AesGcmManagedFileKeyAuthority(Options.Create(new ManagedFileKeyAuthorityOptions
        {
            CurrentKeyId = "test-key",
            Keys = { ["test-key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
        }));
        ManagedTransferService CreateTransfer(IServiceProvider services) => new(
            services.GetRequiredService<MemoryDbContext>(),
            services.GetRequiredService<IRequestActorAccessor>(), clock, store, authority,
            services.GetRequiredService<IPlatformFoundationStore>(), Options.Create(settings));

        var writer = CreateTransfer(first.ServiceProvider);
        var retry = CreateTransfer(second.ServiceProvider);
        using var timeout = new CancellationTokenSource(timeoutAfter);
        var token = timeout.Token;
        try
        {
            using var originalDigest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var project = $"multichunk-{Guid.NewGuid():N}";
            var uploadStart = clock.UtcNow;
            var upload = await writer.CreateUploadAsync(new CreateManagedUploadRequest(
                project, totalBytes, "integration", "create"), token);

            ManagedChunkWriteRequest Chunk(int index, long revision, bool appendToDigest)
            {
                var offset = (long)index * chunkBytes;
                var bytes = new byte[(int)Math.Min(chunkBytes, totalBytes - offset)];
                new Random(index).NextBytes(bytes);
                if (appendToDigest) originalDigest.AppendData(bytes);
                return new ManagedChunkWriteRequest(upload.SessionId, upload.Capability, revision, $"chunk-{index}", index,
                    bytes, Convert.ToHexString(SHA256.HashData(bytes)));
            }

            var firstChunk = await Task.WhenAll(
                writer.UploadChunkAsync(Chunk(0, upload.Revision, appendToDigest: true), token),
                retry.UploadChunkAsync(Chunk(0, upload.Revision, appendToDigest: false), token));
            firstChunk.Should().ContainSingle(result => result.Replayed);
            firstChunk.Should().OnlyContain(result =>
                result.Revision == upload.Revision + 1 && result.BytesTransferred == settings.ChunkBytes);
            db.ChangeTracker.Clear();
            secondDb.ChangeTracker.Clear();
            var revision = firstChunk[0].Revision;
            var chunkCount = (int)((totalBytes + chunkBytes - 1) / chunkBytes);
            var resumeIndex = chunkCount / 2;
            for (var index = 1; index < chunkCount; index++)
            {
                clock.UtcNow = uploadStart + TimeSpan.FromSeconds(1 + (long)index * chunkBytes / settings.NormalizedMaxBytesPerSecond);
                if (index == resumeIndex)
                {
                    var replay = await retry.UploadChunkAsync(Chunk(index - 1, revision - 1, appendToDigest: false), token);
                    replay.Should().Be(new ManagedTransferMutationResult(upload.SessionId, revision, chunkBytes, true));
                    secondDb.ChangeTracker.Clear();
                }
                var transfer = index < resumeIndex ? writer : retry;
                var result = await transfer.UploadChunkAsync(Chunk(index, revision, appendToDigest: true), token);
                result.Replayed.Should().BeFalse();
                revision = result.Revision;
                db.ChangeTracker.Clear();
                secondDb.ChangeTracker.Clear();
            }
            var fileHash = originalDigest.GetHashAndReset();

            var completion = await Task.WhenAll(
                writer.CompleteUploadAsync(upload.SessionId, upload.Capability, revision, "finish", token),
                retry.CompleteUploadAsync(upload.SessionId, upload.Capability, revision, "finish", token));
            completion.Should().ContainSingle(result => result.Replayed);
            completion.Should().OnlyContain(result => result.Revision == revision + 1 && result.BytesTransferred == 0);

            db.ChangeTracker.Clear();
            var session = await db.ManagedTransferSessions.AsNoTracking()
                .SingleAsync(item => item.Id == upload.SessionId, token);
            session.UsedBytes.Should().Be(totalBytes);
            session.Revision.Should().Be(upload.Revision + chunkCount + 1);
            (await db.ManagedTransferOperationRecords.CountAsync(item => item.SessionId == upload.SessionId, token))
                .Should().Be(chunkCount + 2);
            var stored = await db.ManagedObjects.AsNoTracking().Include(item => item.Chunks)
                .SingleAsync(item => item.Id == upload.Object.ObjectId, token);
            stored.Chunks.Should().HaveCount(chunkCount);
            stored.PlaintextSha256.Should().Be(Convert.ToHexString(fileHash).ToLowerInvariant());

            var downloadStart = clock.UtcNow;
            var download = await writer.CreateDownloadAsync(new CreateManagedDownloadRequest(
                project, stored.Id, "integration", "download"), token);
            using var downloadDigest = SHA256.Create();
            await using var output = new CryptoStream(Stream.Null, downloadDigest, CryptoStreamMode.Write);
            var rangeBytes = 3 * chunkBytes + 23;
            var rangeRevision = download.Revision;
            for (long offset = 0; offset < totalBytes; offset += rangeBytes)
            {
                var length = checked((int)Math.Min(rangeBytes, totalBytes - offset));
                clock.UtcNow = downloadStart + TimeSpan.FromSeconds(1 + (offset + length - 1) / settings.NormalizedMaxBytesPerSecond);
                var copied = await writer.CopyRangeAsync(new ManagedRangeReadRequest(
                    download.SessionId, download.Capability, rangeRevision, $"range-{offset}", offset, length), output, token);
                copied.Should().Be(length);
                rangeRevision++;
                db.ChangeTracker.Clear();
            }
            await output.FlushFinalBlockAsync(token);
            downloadDigest.Hash.Should().Equal(fileHash);
            var downloaded = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(item => item.Id == download.SessionId, token);
            downloaded.UsedBytes.Should().Be(totalBytes);
            downloaded.Revision.Should().Be(rangeRevision);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Rewrapped_object_should_read_in_a_fresh_scope_with_only_the_new_key_and_unchanged_ciphertext()
    {
        var factory = environment.GetFactory();
        var root = Path.Combine(FindRepositoryRoot(), ".agent", "local", "managed-storage-tests", Guid.NewGuid().ToString("N"));
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var settings = new ManagedTransferOptions { ChunkBytes = 64 * 1024, MaxRangeBytes = 256 * 1024 };
        var oldKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var newKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var projectId = $"managed-key-rotation-{Guid.NewGuid():N}";
        var chunkBytes = settings.NormalizedChunkBytes;
        var original = RandomNumberGenerator.GetBytes(2 * chunkBytes + 31);
        var originalHash = SHA256.HashData(original);
        const int chunkCount = 3;

        ManagedTransferService CreateTransfer(IServiceProvider services, string currentKeyId, Dictionary<string, string> keys)
        {
            UseBootstrapActor(services);
            return new ManagedTransferService(
                services.GetRequiredService<MemoryDbContext>(),
                services.GetRequiredService<IRequestActorAccessor>(),
                clock,
                new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions { Enabled = true, RootPath = root })),
                new AesGcmManagedFileKeyAuthority(Options.Create(new ManagedFileKeyAuthorityOptions
                {
                    CurrentKeyId = currentKeyId,
                    Keys = keys
                })),
                services.GetRequiredService<IPlatformFoundationStore>(),
                Options.Create(settings));
        }

        async Task<string[]> HashStoredChunksAsync(string storageId)
        {
            var objectPath = Path.Combine(root, storageId[..2], storageId);
            var paths = Directory.GetFiles(objectPath, "*.bin").Order(StringComparer.Ordinal).ToArray();
            paths.Should().HaveCount(chunkCount);

            var hashes = new string[paths.Length];
            for (var index = 0; index < paths.Length; index++)
            {
                await using var ciphertext = File.OpenRead(paths[index]);
                hashes[index] = Convert.ToHexString(await SHA256.HashDataAsync(ciphertext)).ToLowerInvariant();
            }
            return hashes;
        }

        try
        {
            ManagedObject uploaded;
            using (var uploadScope = factory.Services.CreateScope())
            {
                var writer = CreateTransfer(uploadScope.ServiceProvider, "v1", new() { ["v1"] = oldKey });
                var upload = await writer.CreateUploadAsync(new CreateManagedUploadRequest(
                    projectId, original.Length, "rotation-test", "create-upload"), CancellationToken.None);
                var revision = upload.Revision;
                for (var index = 0; index < chunkCount; index++)
                {
                    var offset = index * chunkBytes;
                    var chunk = original.AsSpan(offset, Math.Min(chunkBytes, original.Length - offset)).ToArray();
                    var result = await writer.UploadChunkAsync(new ManagedChunkWriteRequest(
                        upload.SessionId, upload.Capability, revision, $"chunk-{index}", index, chunk,
                        Convert.ToHexString(SHA256.HashData(chunk))), CancellationToken.None);
                    revision = result.Revision;
                }
                await writer.CompleteUploadAsync(upload.SessionId, upload.Capability, revision, "complete-upload", CancellationToken.None);

                var db = uploadScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
                uploaded = await db.ManagedObjects.AsNoTracking().Include(item => item.Chunks)
                    .SingleAsync(item => item.Id == upload.Object.ObjectId);
                uploaded.KeyId.Should().Be("v1");
                uploaded.State.Should().Be(ManagedObjectState.Ready);
            }

            var ciphertextHashes = await HashStoredChunksAsync(uploaded.StorageId);
            ciphertextHashes.Should().Equal(uploaded.Chunks.OrderBy(chunk => chunk.ChunkIndex).Select(chunk => chunk.CiphertextSha256));

            ManagedRangeReadRequest read;
            using (var missingKeyScope = factory.Services.CreateScope())
            {
                var reader = CreateTransfer(missingKeyScope.ServiceProvider, "v2", new() { ["v2"] = newKey });
                var download = await reader.CreateDownloadAsync(new CreateManagedDownloadRequest(
                    projectId, uploaded.Id, "rotation-test", "create-download"), CancellationToken.None);
                read = new ManagedRangeReadRequest(
                    download.SessionId, download.Capability, download.Revision, "range", 0, original.Length);
                await using var rejectedOutput = new MemoryStream();
                var fetch = () => reader.CopyRangeAsync(read, rejectedOutput, CancellationToken.None);
                await fetch.Should().ThrowAsync<CryptographicException>()
                    .WithMessage("Managed file Key Authority does not contain the required key version.");
                rejectedOutput.Length.Should().Be(0);
            }

            using (var rotationScope = factory.Services.CreateScope())
            {
                var rotator = CreateTransfer(rotationScope.ServiceProvider, "v2", new() { ["v1"] = oldKey, ["v2"] = newKey });
                var db = rotationScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
                var rejectedSession = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(session => session.Id == read.SessionId);
                rejectedSession.Revision.Should().Be(read.ExpectedRevision);
                rejectedSession.UsedBytes.Should().Be(0);
                (await db.ManagedTransferOperationRecords.AnyAsync(record =>
                    record.SessionId == read.SessionId && record.RequestId == read.RequestId)).Should().BeFalse();

                await rotator.RewrapObjectKeyAsync(uploaded.Id, CancellationToken.None);
            }

            using var recoveryScope = factory.Services.CreateScope();
            var recoveredReader = CreateTransfer(recoveryScope.ServiceProvider, "v2", new() { ["v2"] = newKey });
            var recoveryDb = recoveryScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var rewrapped = await recoveryDb.ManagedObjects.AsNoTracking().SingleAsync(item => item.Id == uploaded.Id);
            rewrapped.KeyId.Should().Be("v2");
            rewrapped.EncryptionGeneration.Should().Be(uploaded.EncryptionGeneration);
            rewrapped.StorageId.Should().Be(uploaded.StorageId);
            (await HashStoredChunksAsync(rewrapped.StorageId)).Should().Equal(ciphertextHashes);

            await using var recoveredOutput = new MemoryStream();
            var copied = await recoveredReader.CopyRangeAsync(read, recoveredOutput, CancellationToken.None);
            copied.Should().Be(original.Length);
            recoveredOutput.Length.Should().Be(original.Length);
            recoveredOutput.Position = 0;
            (await SHA256.HashDataAsync(recoveredOutput)).Should().Equal(originalHash);

            var recoveredSession = await recoveryDb.ManagedTransferSessions.AsNoTracking().SingleAsync(session => session.Id == read.SessionId);
            recoveredSession.Revision.Should().Be(read.ExpectedRevision + 1);
            recoveredSession.UsedBytes.Should().Be(original.Length);
            var receipt = await recoveryDb.ManagedTransferOperationRecords.AsNoTracking().SingleAsync(record =>
                record.SessionId == read.SessionId && record.RequestId == read.RequestId);
            receipt.BytesTransferred.Should().Be(original.Length);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class CompletionChunkQueryProbe : DbCommandInterceptor
    {
        public List<(string Sql, Dictionary<string, int> IntegerParameters)> Queries { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("managed_object_chunks", StringComparison.OrdinalIgnoreCase))
            {
                var integerParameters = command.Parameters.Cast<DbParameter>()
                    .Where(parameter => parameter.Value is int)
                    .ToDictionary(parameter => parameter.ParameterName.TrimStart('@'), parameter => (int)parameter.Value!);
                Queries.Add((command.CommandText, integerParameters));
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CompletionLockAttemptProbe(string lockKey) : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        private void Observe(DbCommand command)
        {
            if ((command.CommandText.Contains("pg_advisory_xact_lock(", StringComparison.Ordinal) ||
                 command.CommandText.Contains("pg_try_advisory_xact_lock(", StringComparison.Ordinal)) &&
                command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, lockKey)))
                Entered.TrySetResult();
        }
    }

    private sealed class MutableClock(DateTimeOffset value) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = value;
    }

    private sealed class MultiGibStorageFactAttribute : FactAttribute
    {
        public MultiGibStorageFactAttribute()
        {
            if (!DockerTestGate.Current.IsAvailable)
                Skip = DockerTestGate.Current.Reason;
            else if (Environment.GetEnvironmentVariable("RUN_MANAGED_STORAGE_LARGE_OBJECT_TESTS") != "1")
                Skip = "Set RUN_MANAGED_STORAGE_LARGE_OBJECT_TESTS=1 to exercise a real multi-GiB object.";
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ContextHub.slnx"))) return directory.FullName;
        }

        throw new InvalidOperationException("Repository-local ignored test artifact root is unavailable.");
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
