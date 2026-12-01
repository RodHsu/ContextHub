using FluentAssertions;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Memory.IntegrationTests;

public sealed class ManagedObjectReclaimClaimTests
{
    private const string Predecessor = "065_skill_canonical_tag_assignment_receipts.sql";
    private const string Migration = "066_managed_object_reclaim_claims.sql";
    private static readonly DateTimeOffset ClaimedAt = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    [DockerRequiredFact]
    public async Task Migration_after_065_preserves_retained_data_and_enforces_typed_claims()
    {
        await using var postgres = new PostgreSqlBuilder("pgvector/pgvector:pg17")
            .WithName("context-hub-reclaim-claim-" + Guid.NewGuid().ToString("N"))
            .WithLabel("contexthub.test.scope", "managed-object-reclaim-claim")
            .WithPortBinding(5432, true)
            .WithDatabase("contexthub")
            .WithUsername("contexthub")
            .WithPassword("ContextHub_TestFixture_Only")
            .Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        await using var connection = await dataSource.OpenConnectionAsync();
        await ApplyRetainedMigrationsAsync(connection);

        (await ScalarAsync<bool>(connection,
            "SELECT to_regclass('public.managed_object_reclaim_claims') IS NULL")).Should().BeTrue();
        var retainedLedger = await ReadLedgerAsync(connection);
        retainedLedger.Should().ContainKey(Predecessor).And.NotContainKey(Migration);
        var migrated = new DatabaseMigrationHostedService(dataSource, NullLogger<DatabaseMigrationHostedService>.Instance);
        var config = new DbContextOptionsBuilder<MemoryDbContext>().UseNpgsql(dataSource).Options;
        var ready = NewObject(ManagedObjectState.Ready);
        var staged = NewObject(ManagedObjectState.Staged);
        var unclaimed = NewObject(ManagedObjectState.Ready);
        await using (var setup = new MemoryDbContext(config))
        {
            setup.ManagedObjects.AddRange(ready, staged, unclaimed);
            await setup.SaveChangesAsync();
        }

        await migrated.StartAsync(CancellationToken.None);
        var upgradedLedger = await ReadLedgerAsync(connection);
        upgradedLedger.Should().ContainKey(Migration);
        foreach (var (name, timestamp) in retainedLedger)
            upgradedLedger[name].Should().Be(timestamp, "existing migration receipts are preserved");
        (await ScalarAsync<bool>(connection,
            "SELECT to_regclass('public.skill_canonical_tag_assignment_audits') IS NOT NULL")).Should().BeTrue();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM managed_object_reclaim_claims")).Should().Be(0);
        (await ScalarAsync<string[]>(connection, """
            SELECT array_agg(column_name::text ORDER BY ordinal_position)
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'managed_object_reclaim_claims'
            """)).Should().Equal("managed_object_id", "claim_id", "kind", "encryption_generation", "attempt_id",
                "lease_expires_at", "attempt_count", "created_at", "updated_at");

        var primaryClaim = NewClaim(ready.Id);
        var stagedClaim = NewClaim(staged.Id, kind: ManagedObjectReclaimKind.StagedExpiry);
        stagedClaim.AttemptId = Guid.NewGuid();
        stagedClaim.LeaseExpiresAt = ClaimedAt.AddMinutes(5);
        stagedClaim.AttemptCount = 1;
        await using (var writer = new MemoryDbContext(config))
        {
            writer.ManagedObjectReclaimClaims.AddRange(primaryClaim, stagedClaim);
            await writer.SaveChangesAsync();
        }

        await AssertRejectedAsync(NewClaim(ready.Id), PostgresErrorCodes.UniqueViolation);
        await AssertRejectedAsync(NewClaim(unclaimed.Id, claimId: primaryClaim.ClaimId), PostgresErrorCodes.UniqueViolation);
        await AssertRejectedAsync(NewClaim(Guid.NewGuid()), PostgresErrorCodes.ForeignKeyViolation);
        await AssertRejectedAsync(NewClaim(unclaimed.Id, claimId: Guid.Empty), PostgresErrorCodes.CheckViolation, "ck_managed_object_reclaim_claim_ids");
        await AssertRejectedAsync(NewClaim(unclaimed.Id, kind: (ManagedObjectReclaimKind)999), PostgresErrorCodes.CheckViolation, "ck_managed_object_reclaim_claim_kind");
        await AssertRejectedAsync(NewClaim(unclaimed.Id, generation: 0), PostgresErrorCodes.CheckViolation, "ck_managed_object_reclaim_claim_generation");
        await using (var emptyObject = new NpgsqlCommand("""
            INSERT INTO managed_object_reclaim_claims
                (managed_object_id, claim_id, kind, encryption_generation, attempt_count, created_at, updated_at)
            VALUES (@empty, @claim, 'FilePrimary', 2, 0, now(), now())
            """, connection))
        {
            emptyObject.Parameters.AddWithValue("empty", Guid.Empty);
            emptyObject.Parameters.AddWithValue("claim", Guid.NewGuid());
            var insert = () => emptyObject.ExecuteNonQueryAsync();
            var error = (await insert.Should().ThrowAsync<PostgresException>()).Which;
            error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            error.ConstraintName.Should().Be("ck_managed_object_reclaim_claim_ids");
        }

        var invalidTime = NewClaim(unclaimed.Id);
        invalidTime.UpdatedAt = ClaimedAt.AddSeconds(-1);
        await AssertRejectedAsync(invalidTime, PostgresErrorCodes.CheckViolation, "ck_managed_object_reclaim_claim_times");

        var invalidLease = NewClaim(unclaimed.Id);
        invalidLease.AttemptCount = -1;
        await AssertRejectedAsync(invalidLease, PostgresErrorCodes.CheckViolation, "ck_managed_object_reclaim_claim_lease");
        invalidLease.AttemptCount = 0;
        invalidLease.AttemptId = Guid.NewGuid();
        await AssertRejectedAsync(invalidLease, PostgresErrorCodes.CheckViolation, "ck_managed_object_reclaim_claim_lease");
        invalidLease.LeaseExpiresAt = ClaimedAt.AddSeconds(1);
        await AssertRejectedAsync(invalidLease, PostgresErrorCodes.CheckViolation, "ck_managed_object_reclaim_claim_lease");
        invalidLease.AttemptCount = 1;
        invalidLease.AttemptId = Guid.Empty;
        await AssertRejectedAsync(invalidLease, PostgresErrorCodes.CheckViolation, "ck_managed_object_reclaim_claim_lease");
        invalidLease.AttemptId = Guid.NewGuid();
        invalidLease.LeaseExpiresAt = ClaimedAt;
        await AssertRejectedAsync(invalidLease, PostgresErrorCodes.CheckViolation, "ck_managed_object_reclaim_claim_lease");

        await using (var remove = new NpgsqlCommand("DELETE FROM managed_objects WHERE id = @id", connection))
        {
            remove.Parameters.AddWithValue("id", ready.Id);
            var action = () => remove.ExecuteNonQueryAsync();
            (await action.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        }

        await migrated.StartAsync(CancellationToken.None);
        (await ReadLedgerAsync(connection)).Should().BeEquivalentTo(upgradedLedger);
        await using var reader = new MemoryDbContext(config);
        var storedClaim = await reader.ManagedObjectReclaimClaims.SingleAsync(x => x.ManagedObjectId == staged.Id);
        storedClaim.Should().BeEquivalentTo(stagedClaim);
        (await reader.ManagedObjectReclaimClaims.AsNoTracking().SingleAsync(x => x.ManagedObjectId == ready.Id))
            .Should().BeEquivalentTo(primaryClaim);
        (await reader.ManagedObjects.AsNoTracking().SingleAsync(x => x.Id == ready.Id)).Should().BeEquivalentTo(ready);
        storedClaim.AttemptId = null;
        storedClaim.LeaseExpiresAt = null;
        storedClaim.UpdatedAt = ClaimedAt.AddMinutes(1);
        await reader.SaveChangesAsync();
        var pending = await reader.ManagedObjectReclaimClaims.AsNoTracking().SingleAsync(x => x.ManagedObjectId == staged.Id);
        pending.Should().BeEquivalentTo(storedClaim);
        pending.AttemptCount.Should().Be(1);

        async Task AssertRejectedAsync(ManagedObjectReclaimClaim invalid, string errorCode, string? constraint = null)
        {
            await using var db = new MemoryDbContext(config);
            db.ManagedObjectReclaimClaims.Add(invalid);
            var save = () => db.SaveChangesAsync();
            var error = (await save.Should().ThrowAsync<DbUpdateException>())
                .Which.InnerException.Should().BeOfType<PostgresException>().Subject;
            error.SqlState.Should().Be(errorCode);
            if (constraint is not null) error.ConstraintName.Should().Be(constraint);
        }
    }

    private static ManagedObjectReclaimClaim NewClaim(Guid objectId, Guid? claimId = null,
        ManagedObjectReclaimKind kind = ManagedObjectReclaimKind.FilePrimary, int generation = 2) => new()
        {
            ManagedObjectId = objectId,
            ClaimId = claimId ?? Guid.NewGuid(),
            Kind = kind,
            EncryptionGeneration = generation,
            CreatedAt = ClaimedAt,
            UpdatedAt = ClaimedAt
        };

    private static ManagedObject NewObject(ManagedObjectState state) => new()
    {
        ProjectId = "reclaim-claim-fixture",
        State = state,
        StorageId = new string('0', 32) + Guid.NewGuid().ToString("N"),
        PlaintextLength = 1,
        ChunkSize = 65536,
        ChunkCount = 1,
        EncryptionGeneration = 2,
        KeyId = "synthetic",
        WrappedDek = new byte[32],
        WrapNonce = new byte[12],
        WrapTag = new byte[16],
        StagedUntil = ClaimedAt.AddMinutes(10),
        CreatedAt = ClaimedAt,
        UpdatedAt = ClaimedAt
    };

    private static async Task ApplyRetainedMigrationsAsync(NpgsqlConnection connection)
    {
        await using (var ledger = new NpgsqlCommand("""
            CREATE TABLE schema_migrations
            (
                name text PRIMARY KEY,
                applied_at timestamptz NOT NULL DEFAULT now()
            )
            """, connection))
            await ledger.ExecuteNonQueryAsync();

        const string prefix = "Memory.Infrastructure.Sql.Migrations.";
        var assembly = typeof(DatabaseMigrationHostedService).Assembly;
        var retained = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .TakeWhile(name => string.CompareOrdinal(name[prefix.Length..], Predecessor) <= 0);
        foreach (var name in retained)
        {
            using var script = new StreamReader(assembly.GetManifestResourceStream(name)!);
            await using var transaction = await connection.BeginTransactionAsync();
            await using var ddl = new NpgsqlCommand(await script.ReadToEndAsync(), connection, transaction);
            ddl.CommandTimeout = 300;
            await ddl.ExecuteNonQueryAsync();
            await using var receipt = new NpgsqlCommand("INSERT INTO schema_migrations (name) VALUES (@name)", connection, transaction);
            receipt.Parameters.AddWithValue("name", name[prefix.Length..]);
            await receipt.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }
    }

    private static async Task<Dictionary<string, DateTime>> ReadLedgerAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("SELECT name, applied_at FROM schema_migrations", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var ledger = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
            ledger.Add(reader.GetString(0), reader.GetDateTime(1));
        return ledger;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
