using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class ManagedCiphertextAuditServiceTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Audit_resumes_a_bounded_ciphertext_pass_and_distinguishes_missing_invalid_and_unavailable_storage()
    {
        const int chunkSize = 64 * 1024;
        const int tailLength = 17;
        var services = environment.GetFactory().Services;
        using var seed = services.CreateScope();
        var database = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var dataSource = seed.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        var owner = await database.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
        var now = DateTimeOffset.UtcNow;
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "managed-storage-tests", Guid.NewGuid().ToString("N")));

        try
        {
            var options = new ManagedObjectStorageOptions { Enabled = true, RootPath = directory.FullName };
            var store = new FileSystemManagedObjectStore(Options.Create(options));
            var large = NewObject("a0000000-0000-0000-0000-000000000001", ManagedCiphertextAuditService.MaximumChunksPerTick + 1);
            var corrupt = NewObject("a0000000-0000-0000-0000-000000000002");
            var missing = NewObject("a0000000-0000-0000-0000-000000000003");
            var malformed = NewObject("a0000000-0000-0000-0000-000000000004");
            var secret = NewObject("a0000000-0000-0000-0000-000000000005");
            secret.SecurityDomain = ManagedObjectSecurityDomain.Secret;
            var claimed = NewObject("a0000000-0000-0000-0000-000000000006");
            database.ManagedObjects.AddRange(large, corrupt, missing, malformed, secret, claimed);
            database.ManagedObjectReclaimClaims.Add(new()
            {
                ManagedObjectId = claimed.Id,
                ClaimId = Guid.NewGuid(),
                Kind = ManagedObjectReclaimKind.FilePrimary,
                EncryptionGeneration = claimed.EncryptionGeneration,
                CreatedAt = now,
                UpdatedAt = now
            });

            for (var index = 0; index < large.ChunkCount; index++)
            {
                await AddChunkAsync(large, index, index % 2 == 0
                    ? ManagedChunkLocatorFormat.ImmutableAttempt
                    : ManagedChunkLocatorFormat.LegacyIndex);
            }
            await AddChunkAsync(corrupt, 0, ManagedChunkLocatorFormat.ImmutableAttempt, corruptBytes: true);
            await AddChunkAsync(missing, 0, ManagedChunkLocatorFormat.LegacyIndex, absent: true);
            await AddChunkAsync(malformed, 0, ManagedChunkLocatorFormat.ImmutableAttempt, invalidOffset: true);
            await database.SaveChangesAsync();

            var first = await RunTickAsync();
            first.Status.Should().Be(ManagedCiphertextAuditTickStatus.Progressed);
            first.Totals!.VerifiedChunks.Should().Be(ManagedCiphertextAuditService.MaximumChunksPerTick);
            var savedFirstPage = await ReadProgressAsync();
            using (var firstPage = JsonDocument.Parse(savedFirstPage))
            {
                var position = firstPage.RootElement.GetProperty("position");
                position.GetProperty("currentObjectId").GetGuid().Should().Be(large.Id);
                position.GetProperty("upperObjectId").GetGuid().Should().Be(malformed.Id);
                position.GetProperty("nextChunkIndex").GetInt32().Should().Be(ManagedCiphertextAuditService.MaximumChunksPerTick);
            }
            savedFirstPage.Should().NotContain(large.StorageId);

            await MakeNextTickEligibleAsync();
            options.RootPath = Path.Combine(directory.FullName, "inaccessible");
            var unavailable = await RunTickAsync();
            unavailable.Status.Should().Be(ManagedCiphertextAuditTickStatus.StorageUnavailable);
            unavailable.Totals.Should().Be(first.Totals);
            (await ReadProgressAsync()).Should().Be(savedFirstPage);

            await MakeNextTickEligibleAsync();
            options.RootPath = directory.FullName;
            var final = await RunTickAsync();
            final.Status.Should().Be(ManagedCiphertextAuditTickStatus.PassFinished);
            final.Totals.Should().Be(new ManagedCiphertextAuditTotals(
                VerifiedChunks: large.ChunkCount, MissingChunks: 1, IntegrityFailures: 1, InvalidManifests: 1,
                ObservedBytes: (long)ManagedCiphertextAuditService.MaximumChunksPerTick * chunkSize + 2 * tailLength));
            await using (var command = dataSource.CreateCommand("""
                SELECT progress IS NULL AND last_completion IS NOT NULL AND last_completed_at IS NOT NULL
                FROM authority.managed_ciphertext_audit_state WHERE scope = 1
                """))
                (await command.ExecuteScalarAsync()).Should().Be(true);

            var objectIds = new[] { large.Id, corrupt.Id, missing.Id, malformed.Id, secret.Id, claimed.Id };
            (await database.ManagedObjects.AsNoTracking().Where(item => objectIds.Contains(item.Id))
                .Select(item => item.State).ToArrayAsync()).Should().OnlyContain(value => value == ManagedObjectState.Ready);

            ManagedObject NewObject(string id, int chunkCount = 1) => new()
            {
                Id = Guid.Parse(id),
                TenantId = owner.TenantId,
                OwnerUserId = owner.Id,
                ProjectId = "ciphertext-audit-fixture",
                State = ManagedObjectState.Ready,
                StorageId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
                PlaintextLength = (chunkCount - 1L) * chunkSize + tailLength,
                ChunkSize = chunkSize,
                ChunkCount = chunkCount,
                KeyId = "fixture-no-keys-needed",
                WrappedDek = new byte[32],
                WrapNonce = new byte[12],
                WrapTag = new byte[16],
                CreatedAt = now,
                UpdatedAt = now,
                StagedUntil = now
            };

            async Task AddChunkAsync(ManagedObject item, int index, ManagedChunkLocatorFormat format,
                bool corruptBytes = false, bool absent = false, bool invalidOffset = false)
            {
                var size = index == item.ChunkCount - 1 ? tailLength : chunkSize;
                var bytes = RandomNumberGenerator.GetBytes(size);
                var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var chunk = new ManagedObjectChunk
                {
                    ManagedObjectId = item.Id,
                    ChunkIndex = index,
                    LocatorFormat = format,
                    PlaintextOffset = (long)index * chunkSize + (invalidOffset ? 1 : 0),
                    PlaintextLength = size,
                    CiphertextLength = size,
                    Nonce = RandomNumberGenerator.GetBytes(12),
                    AuthenticationTag = new byte[16],
                    PlaintextSha256 = digest,
                    CiphertextSha256 = digest,
                    CreatedAt = now
                };
                if (corruptBytes) bytes[0] ^= 1;
                if (!absent)
                    await store.PutChunkAsync(ManagedChunkAddress.ForChunk(item.StorageId, chunk), bytes, CancellationToken.None);
                database.ManagedObjectChunks.Add(chunk);
            }

            async Task<ManagedCiphertextAuditTickResult> RunTickAsync()
            {
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
                var audit = new ManagedCiphertextAuditService(new(db, store), new ManagedCiphertextAuditStateStore(dataSource), new SystemClock());
                return await audit.RunAsync(CancellationToken.None);
            }

            async Task<string> ReadProgressAsync()
            {
                await using var command = dataSource.CreateCommand(
                    "SELECT progress::text FROM authority.managed_ciphertext_audit_state WHERE scope = 1");
                return (string)(await command.ExecuteScalarAsync())!;
            }

            async Task MakeNextTickEligibleAsync()
            {
                await using var command = dataSource.CreateCommand(
                    "UPDATE authority.managed_ciphertext_audit_state SET eligible_at = clock_timestamp() WHERE scope = 1 AND lease_token IS NULL");
                (await command.ExecuteNonQueryAsync()).Should().Be(1);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
