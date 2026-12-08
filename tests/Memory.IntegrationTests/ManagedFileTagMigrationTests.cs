using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Memory.IntegrationTests;

public sealed class ManagedFileTagMigrationTests
{
    private const string PreviousMigration = "070_managed_ciphertext_audit_state.sql";
    private const string Migration = "071_file_canonical_tag_assignment_receipts.sql";
    private const string Project = "migration-file-tag";

    [DockerRequiredFact]
    public async Task Migration_after_070_rejects_conflicting_schema_and_preserves_retained_file_tags_and_ledger()
    {
        await using var postgres = new PostgreSqlBuilder("pgvector/pgvector:pg17")
            .WithName("context-hub-file-tag-migration-" + Guid.NewGuid().ToString("N"))
            .WithLabel("contexthub.test.scope", "file-tag-migration")
            .WithPortBinding(5432, true)
            .WithDatabase("contexthub")
            .WithUsername("contexthub")
            .WithPassword("ContextHub_TestFixture_Only")
            .Build();
        await postgres.StartAsync();
        await using var source = NpgsqlDataSource.Create(postgres.GetConnectionString());
        await using var connection = await source.OpenConnectionAsync();
        await ApplyThroughPreviousAsync(connection);

        var retainedLedger = await ReadLedgerAsync(connection);
        retainedLedger.Should().ContainKey(PreviousMigration).And.NotContainKey(Migration);
        var options = new DbContextOptionsBuilder<MemoryDbContext>().UseNpgsql(source).Options;
        await using var db = new MemoryDbContext(options);
        var retained = await SeedAsync(db);
        var legacyTelemetryId = Guid.NewGuid();
        await InsertLegacyTelemetryAsync(legacyTelemetryId);
        var clock = new SystemClock();
        var actor = new RequestActorAccessor
        {
            Current = new(retained.TenantId, retained.OwnerId, "fixture", TenantUserRole.Owner,
                [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [Project], true)
        };
        var foundation = new PlatformFoundationStore(db, actor, clock, new EffectiveRightsEvaluator());
        await foundation.UpsertExplicitGrantAsync(new(null, Project, retained.OwnerId.ToString("D"), "metadata",
            AuthorizationEffect.Allow, "fixture-metadata", 0, "File", retained.FileId.ToString("D")), default);
        var reads = new ManagedFileReadService(db, actor, foundation);
        await AssertOldReadAsync();

        // These columns let a permissive CREATE TABLE IF NOT EXISTS proceed to the indexes and trigger.
        await ExecuteAsync(connection, """
            CREATE TABLE file_canonical_tag_assignment_audits (
                tenant_id uuid, actor_user_id uuid, project_key text, request_id text, binding_id uuid, fixture_marker text
            );
            INSERT INTO file_canonical_tag_assignment_audits (fixture_marker) VALUES ('retained collision');
            """);
        var migrator = new DatabaseMigrationHostedService(source, NullLogger<DatabaseMigrationHostedService>.Instance);
        var rejected = await FluentActions.Invoking(() => migrator.StartAsync(default)).Should().ThrowAsync<PostgresException>();
        rejected.Which.SqlState.Should().Be(PostgresErrorCodes.DuplicateTable);
        (await ReadLedgerAsync(connection)).Should().BeEquivalentTo(retainedLedger);
        (await ScalarAsync<string>(connection, "SELECT fixture_marker FROM file_canonical_tag_assignment_audits"))
            .Should().Be("retained collision");
        (await ScalarAsync<bool>(connection, """
            SELECT to_regclass('public.ux_file_canonical_tag_assignment_request') IS NULL
               AND to_regclass('public.ux_file_canonical_tag_assignment_binding') IS NULL
               AND NOT EXISTS (SELECT 1 FROM pg_trigger
                              WHERE tgrelid = 'public.file_canonical_tag_assignment_audits'::regclass AND NOT tgisinternal)
            """)).Should().BeTrue();
        await AssertOldReadAsync();

        // The connection and conflicting table both belong to the disposable test container.
        await ExecuteAsync(connection, "DROP TABLE public.file_canonical_tag_assignment_audits");
        await migrator.StartAsync(default);
        var upgradedLedger = await ReadLedgerAsync(connection);
        upgradedLedger.Should().ContainKey(Migration)
            .And.ContainKey("077_tenant_member_invitations.sql")
            .And.ContainKey("078_canonical_tag_telemetry_event_metadata.sql");
        upgradedLedger["078_canonical_tag_telemetry_event_metadata.sql"]
            .Should().BeOnOrAfter(upgradedLedger["077_tenant_member_invitations.sql"]);
        foreach (var (name, timestamp) in retainedLedger)
            upgradedLedger[name].Should().Be(timestamp);
        await migrator.StartAsync(default);
        (await ReadLedgerAsync(connection)).Should().BeEquivalentTo(upgradedLedger);
        await AssertOldReadAsync();
        await InsertLegacyTelemetryAsync(Guid.NewGuid());
        var telemetry = await db.CanonicalTagTelemetryEvents.AsNoTracking()
            .Where(entry => entry.DefinitionId == retained.Tag.TagId).ToArrayAsync();
        telemetry.Should().HaveCount(2).And.OnlyContain(entry =>
            entry.ResultCount == null && entry.Locale == null &&
            entry.ReasonCode == "FilterApplied" && entry.QueryHash == "");
        telemetry.Should().ContainSingle(entry => entry.Id == legacyTelemetryId);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM authority.managed_ciphertext_audit_state WHERE scope = 1"))
            .Should().Be(1);

        (await ScalarAsync<string[]>(connection, """
            SELECT array_agg(column_name::text ORDER BY ordinal_position)
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'file_canonical_tag_assignment_audits'
            """)).Should().Equal("id", "tenant_id", "actor_user_id", "project_id", "project_key", "file_id", "file_version_id",
                "classification_revision", "definition_id", "binding_id", "request_id", "previous_definition_revision",
                "definition_revision", "assigned_at");
        (await ScalarAsync<string[]>(connection, """
            SELECT array_agg(conname::text ORDER BY conname)
            FROM pg_constraint
            WHERE conrelid = 'public.file_canonical_tag_assignment_audits'::regclass
            """)).Should().BeEquivalentTo("file_canonical_tag_assignment_audits_pkey", "ck_file_canonical_tag_assignment_scope",
                "ck_file_canonical_tag_assignment_request", "ck_file_canonical_tag_assignment_revision");
        var indexes = await ScalarAsync<string[]>(connection, """
            SELECT array_agg(indexdef ORDER BY indexname)
            FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'file_canonical_tag_assignment_audits'
            """);
        indexes.Should().HaveCount(3);
        indexes.Should().Contain(index => index.Contains("UNIQUE INDEX ux_file_canonical_tag_assignment_request", StringComparison.Ordinal) &&
            index.EndsWith("(tenant_id, actor_user_id, project_key, request_id)", StringComparison.Ordinal));
        indexes.Should().Contain(index => index.Contains("UNIQUE INDEX ux_file_canonical_tag_assignment_binding", StringComparison.Ordinal) &&
            index.EndsWith("(binding_id)", StringComparison.Ordinal));
        (await ScalarAsync<long>(connection, """
            SELECT count(*) FROM pg_trigger
            WHERE tgrelid = 'public.file_canonical_tag_assignment_audits'::regclass AND NOT tgisinternal
              AND tgname = 'trg_file_canonical_tag_assignment_audit_immutable' AND tgenabled = 'O'
              AND tgtype = 27 AND tgfoid = 'audit.reject_immutable_mutation()'::regprocedure
            """)).Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM file_canonical_tag_assignment_audits")).Should().Be(0);

        var receipt = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO file_canonical_tag_assignment_audits
              (id, tenant_id, actor_user_id, project_id, project_key, file_id, file_version_id,
               classification_revision, definition_id, binding_id, request_id, previous_definition_revision, definition_revision, assigned_at)
            VALUES ({receipt}, {retained.TenantId}, {retained.OwnerId}, {Project}, public.project_identity_key({Project}),
                    {retained.FileId}, {retained.FileVersionId}, 1, {retained.Tag.TagId}, {retained.Tag.BindingId},
                    'migration-probe', 1, 2, now())
            """);
        await FluentActions.Invoking(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE file_canonical_tag_assignment_audits SET assigned_at = now() WHERE id = {receipt}"))
            .Should().ThrowAsync<PostgresException>();
        await FluentActions.Invoking(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM file_canonical_tag_assignment_audits WHERE id = {receipt}"))
            .Should().ThrowAsync<PostgresException>();
        (await ScalarAsync<Guid>(connection, "SELECT id FROM file_canonical_tag_assignment_audits")).Should().Be(receipt);

        async Task AssertOldReadAsync()
        {
            var result = await reads.ListCanonicalTagsAsync(Project, retained.FileId, 10, 0, default);
            result.Should().NotBeNull();
            result!.Items.Should().Equal(retained.Tag);
        }

        Task InsertLegacyTelemetryAsync(Guid id) => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO canonical_tag_telemetry_events
              (id, tenant_id, owner_user_id, definition_id, project_id, kind, reason_code, query_hash, resource_type, actor_type, created_at)
            VALUES ({id}, {retained.TenantId}, {retained.OwnerId}, {retained.Tag.TagId}, {Project},
                    'FilterUse', 'FilterApplied', '', 'File', 'Agent', now())
            """);
    }

    [DockerRequiredFact]
    public async Task Migration_after_071_rejects_conflicting_schema_and_preserves_file_binding_receipt_and_ledger()
    {
        const string nextMigration = "072_memory_canonical_tag_assignment_receipts.sql";
        await using var postgres = new PostgreSqlBuilder("pgvector/pgvector:pg17")
            .WithName("context-hub-memory-tag-migration-" + Guid.NewGuid().ToString("N"))
            .WithLabel("contexthub.test.scope", "memory-tag-migration")
            .WithPortBinding(5432, true)
            .WithDatabase("contexthub")
            .WithUsername("contexthub")
            .WithPassword("ContextHub_TestFixture_Only")
            .Build();
        await postgres.StartAsync();
        await using var source = NpgsqlDataSource.Create(postgres.GetConnectionString());
        await using var connection = await source.OpenConnectionAsync();
        await ApplyThroughPreviousAsync(connection, Migration);

        var retainedLedger = await ReadLedgerAsync(connection);
        retainedLedger.Should().ContainKey(Migration).And.NotContainKey(nextMigration);
        var options = new DbContextOptionsBuilder<MemoryDbContext>().UseNpgsql(source).Options;
        await using var db = new MemoryDbContext(options);
        var retained = await SeedAsync(db);
        var fileReceipt = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE canonical_tag_definitions SET revision = 2 WHERE id = {retained.Tag.TagId};
            INSERT INTO file_canonical_tag_assignment_audits
              (id, tenant_id, actor_user_id, project_id, project_key, file_id, file_version_id,
               classification_revision, definition_id, binding_id, request_id, previous_definition_revision, definition_revision, assigned_at)
            VALUES ({fileReceipt}, {retained.TenantId}, {retained.OwnerId}, {Project}, public.project_identity_key({Project}),
                    {retained.FileId}, {retained.FileVersionId}, 1, {retained.Tag.TagId}, {retained.Tag.BindingId},
                    'retained-file-071', 1, 2, now());
            """);
        const string retainedRows = """
            SELECT jsonb_build_array(to_jsonb(receipt), to_jsonb(binding), to_jsonb(definition))::text
            FROM file_canonical_tag_assignment_audits receipt
            JOIN canonical_tag_bindings binding ON binding.id = receipt.binding_id
            JOIN canonical_tag_definitions definition ON definition.id = receipt.definition_id
            WHERE receipt.request_id = 'retained-file-071'
            """;
        var fileBefore = await ScalarAsync<string>(connection, retainedRows);
        fileBefore.Should().Contain(fileReceipt.ToString("D")).And.Contain(retained.Tag.BindingId.ToString("D"));

        await ExecuteAsync(connection, """
            CREATE TABLE memory_canonical_tag_assignment_audits (
                tenant_id uuid, actor_user_id uuid, project_key text, request_id text, binding_id uuid, fixture_marker text
            );
            INSERT INTO memory_canonical_tag_assignment_audits (fixture_marker) VALUES ('retained collision');
            """);
        var migrator = new DatabaseMigrationHostedService(source, NullLogger<DatabaseMigrationHostedService>.Instance);
        var rejected = await FluentActions.Invoking(() => migrator.StartAsync(default)).Should().ThrowAsync<PostgresException>();
        rejected.Which.SqlState.Should().Be(PostgresErrorCodes.DuplicateTable);
        (await ReadLedgerAsync(connection)).Should().BeEquivalentTo(retainedLedger);
        (await ScalarAsync<string>(connection, retainedRows)).Should().Be(fileBefore);
        (await ScalarAsync<string>(connection, "SELECT fixture_marker FROM memory_canonical_tag_assignment_audits"))
            .Should().Be("retained collision");
        (await ScalarAsync<bool>(connection, """
            SELECT to_regclass('public.ux_memory_canonical_tag_assignment_request') IS NULL
               AND to_regclass('public.ux_memory_canonical_tag_assignment_binding') IS NULL
               AND NOT EXISTS (SELECT 1 FROM pg_trigger
                              WHERE tgrelid = 'public.memory_canonical_tag_assignment_audits'::regclass AND NOT tgisinternal)
            """)).Should().BeTrue();

        // This malformed table was created only inside the disposable fixture database.
        await ExecuteAsync(connection, "DROP TABLE public.memory_canonical_tag_assignment_audits");
        await migrator.StartAsync(default);
        var upgradedLedger = await ReadLedgerAsync(connection);
        upgradedLedger.Should().ContainKey(nextMigration);
        foreach (var (name, timestamp) in retainedLedger)
            upgradedLedger[name].Should().Be(timestamp);
        await migrator.StartAsync(default);
        (await ReadLedgerAsync(connection)).Should().BeEquivalentTo(upgradedLedger);
        (await ScalarAsync<string>(connection, retainedRows)).Should().Be(fileBefore);

        (await ScalarAsync<string[]>(connection, """
            SELECT array_agg(column_name::text ORDER BY ordinal_position)
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'memory_canonical_tag_assignment_audits'
            """)).Should().Equal("id", "tenant_id", "actor_user_id", "project_id", "project_key", "resource_type", "target_id",
                "target_version", "definition_id", "binding_id", "request_id", "previous_definition_revision", "definition_revision", "assigned_at");
        (await ScalarAsync<long>(connection, """
            SELECT count(*) FROM pg_trigger
            WHERE tgrelid = 'public.memory_canonical_tag_assignment_audits'::regclass AND NOT tgisinternal
              AND tgname = 'trg_memory_canonical_tag_assignment_audit_immutable' AND tgenabled = 'O'
              AND tgtype = 27 AND tgfoid = 'audit.reject_immutable_mutation()'::regprocedure
            """)).Should().Be(1);

        var memoryReceipt = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO memory_canonical_tag_assignment_audits
              (id, tenant_id, actor_user_id, project_id, project_key, resource_type, target_id, target_version,
               definition_id, binding_id, request_id, previous_definition_revision, definition_revision, assigned_at)
            VALUES ({memoryReceipt}, {retained.TenantId}, {retained.OwnerId}, {Project}, public.project_identity_key({Project}),
                    'Project', {Guid.NewGuid()}, 1, {retained.Tag.TagId}, {Guid.NewGuid()}, 'migration-probe', 2, 3, now());
            """);
        await FluentActions.Invoking(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE memory_canonical_tag_assignment_audits SET assigned_at = now() WHERE id = {memoryReceipt}"))
            .Should().ThrowAsync<PostgresException>();
        await FluentActions.Invoking(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM memory_canonical_tag_assignment_audits WHERE id = {memoryReceipt}"))
            .Should().ThrowAsync<PostgresException>();
        await FluentActions.Invoking(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM file_canonical_tag_assignment_audits WHERE id = {fileReceipt}"))
            .Should().ThrowAsync<PostgresException>();
        (await ScalarAsync<Guid>(connection, "SELECT id FROM memory_canonical_tag_assignment_audits")).Should().Be(memoryReceipt);
        (await ScalarAsync<string>(connection, retainedRows)).Should().Be(fileBefore);
    }

    private static async Task<Retained> SeedAsync(MemoryDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Slug = "file-tag-migration", DisplayName = "Synthetic file tag tenant" };
        var owner = new TenantUser { TenantId = tenant.Id, Username = "fixture" };
        db.Tenants.Add(tenant);
        db.TenantUsers.Add(owner);
        await db.SaveChangesAsync();
        var file = new FileAsset
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = Project,
            State = FileAssetState.Active,
            LogicalFileName = "retained.txt",
            NormalizedFileName = "retained.txt",
            CreatedByActorId = "fixture",
            CreatedAt = now,
            UpdatedAt = now
        };
        var storage = new ManagedObject
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = Project,
            State = ManagedObjectState.Ready,
            StorageId = new string('a', 64),
            PlaintextLength = 1,
            ChunkSize = 65536,
            ChunkCount = 1,
            KeyId = "fixture",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            CreatedAt = now,
            UpdatedAt = now,
            StagedUntil = now
        };
        var version = new FileVersion
        {
            FileAsset = file,
            ManagedObject = storage,
            VersionNumber = 1,
            ContentSha256 = new string('b', 64),
            ContentType = "text/plain",
            DeduplicationScopeKey = "retained-file-tag-fixture",
            Lifecycle = FileVersionLifecycle.Ready,
            Classification = FileClassification.Normal,
            SearchProjectionAllowed = true,
            LastScanAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        var definition = new CanonicalTagDefinition
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = Project,
            CanonicalName = "Retained tag",
            NormalizedName = "retained-tag",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.FileVersions.Add(version);
        db.CanonicalTagDefinitions.Add(definition);
        await db.SaveChangesAsync();
        var binding = new CanonicalTagBinding
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = Project,
            DefinitionId = definition.Id,
            ResourceType = "File",
            ResourceId = file.Id.ToString("D"),
            CreatedAt = now
        };
        db.CanonicalTagBindings.Add(binding);
        await db.SaveChangesAsync();
        return new(tenant.Id, owner.Id, file.Id, version.Id, new(binding.Id, definition.Id, definition.CanonicalName, definition.Revision));
    }

    private static async Task ApplyThroughPreviousAsync(NpgsqlConnection connection, string lastMigration = PreviousMigration)
    {
        await ExecuteAsync(connection, "CREATE TABLE schema_migrations(name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())");
        const string prefix = "Memory.Infrastructure.Sql.Migrations.";
        var assembly = typeof(DatabaseMigrationHostedService).Assembly;
        var retained = assembly.GetManifestResourceNames()
            .Where(resource => resource.StartsWith(prefix, StringComparison.Ordinal) && resource.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .TakeWhile(resource => string.CompareOrdinal(resource[prefix.Length..], lastMigration) <= 0);
        foreach (var resource in retained)
        {
            using var script = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            await using var transaction = await connection.BeginTransactionAsync();
            await using var ddl = new NpgsqlCommand(await script.ReadToEndAsync(), connection, transaction) { CommandTimeout = 300 };
            await ddl.ExecuteNonQueryAsync();
            await using var receipt = new NpgsqlCommand("INSERT INTO schema_migrations (name) VALUES (@name)", connection, transaction);
            receipt.Parameters.AddWithValue("name", resource[prefix.Length..]);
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

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private sealed record Retained(Guid TenantId, Guid OwnerId, Guid FileId, Guid FileVersionId, ManagedFileCanonicalTag Tag);
}
