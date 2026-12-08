using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class CacheReleaseMigrationTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Adjudication_before_cache_migrations_must_preserve_both_receipts_and_append_only_ledger()
        => await RehearseAsync(adjudicationFirst: true);

    [DockerRequiredFact]
    public async Task Adjudication_after_cache_migrations_must_preserve_both_receipts_and_append_only_ledger()
        => await RehearseAsync(adjudicationFirst: false);

    [DockerRequiredFact]
    public async Task Tenant_invitations_upgrade_preserves_legacy_ownership_and_rolls_back_an_interrupted_migration()
    {
        const string migration = "077_tenant_member_invitations.sql";
        const string project = "isolation-rehearsal";
        var database = "isolation_" + Guid.NewGuid().ToString("N");
        await using var admin = NpgsqlDataSource.Create(environment.PostgresConnectionString!);
        await using (var create = admin.CreateCommand($"CREATE DATABASE {database}"))
            await create.ExecuteNonQueryAsync();
        var connection = new NpgsqlConnectionStringBuilder(environment.PostgresConnectionString!) { Database = database };
        try
        {
            await using var source = NpgsqlDataSource.Create(connection.ConnectionString);
            await PreparePreviousSchemaAsync(source, "076");
            var dbOptions = new DbContextOptionsBuilder<MemoryDbContext>().UseNpgsql(source, options => options.UseVector()).Options;
            await using var db = new MemoryDbContext(dbOptions);
            var tenant = new Tenant { Slug = "fixture-a", DisplayName = "Tenant A" };
            var foreignTenant = new Tenant { Slug = "fixture-b", DisplayName = "Tenant B" };
            var owner = new TenantUser { TenantId = tenant.Id, Tenant = tenant, Username = "fixture", Role = TenantUserRole.Admin };
            var other = new TenantUser { TenantId = tenant.Id, Tenant = tenant, Username = "other", Role = TenantUserRole.Member };
            var foreign = new TenantUser { TenantId = foreignTenant.Id, Tenant = foreignTenant, Username = "fixture", Role = TenantUserRole.Admin };
            db.Tenants.AddRange(tenant, foreignTenant);
            db.TenantUsers.AddRange(owner, other, foreign);
            await db.SaveChangesAsync();

            var known = new ProjectWorkItem { TenantId = tenant.Id, OwnerUserId = owner.Id, ProjectId = project, Title = "Owned" };
            var unowned = new ProjectWorkItem { ProjectId = project, Title = "Unassigned" };
            db.ProjectWorkItems.AddRange(known, unowned);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var migrator = new DatabaseMigrationHostedService(source, NullLogger<DatabaseMigrationHostedService>.Instance);
            await using (var collision = source.CreateCommand("CREATE INDEX ux_tenant_member_invitations_code_digest ON tenant_users (username)"))
                await collision.ExecuteNonQueryAsync();

            var failure = await Assert.ThrowsAsync<PostgresException>(() => migrator.StartAsync(default));
            failure.SqlState.Should().Be(PostgresErrorCodes.DuplicateTable);
            await using var table = source.CreateCommand("SELECT to_regclass('tenant_member_invitations')::text");
            (await table.ExecuteScalarAsync()).Should().Be(DBNull.Value);
            await using var receipt = source.CreateCommand("SELECT count(*) FROM schema_migrations WHERE name = @name");
            receipt.Parameters.AddWithValue("name", migration);
            (await receipt.ExecuteScalarAsync()).Should().Be(0L);

            await using (var clear = source.CreateCommand("DROP INDEX ux_tenant_member_invitations_code_digest"))
                await clear.ExecuteNonQueryAsync();
            await migrator.StartAsync(default);
            await migrator.StartAsync(default);
            (await receipt.ExecuteScalarAsync()).Should().Be(1L);
            (await db.TenantMemberInvitations.CountAsync()).Should().Be(0);

            var check = await db.ProjectWorkItems.AsNoTracking().SingleAsync(item => item.Id == unowned.Id);
            check.TenantId.Should().BeNull();
            check.OwnerUserId.Should().BeNull();
            var actors = new RehearsalActorAccessor();
            var service = new ProjectWorkItemService(db, actors, new SystemClock());
            foreach (var account in new[] { owner, other, foreign })
            {
                actors.Current = new(account.TenantId, account.Id, account.Username, account.Role,
                    [SecurityScopes.MemoryRead], [project], IsAuthenticated: true);
                (await service.GetInProjectAsync(project, unowned.Id, false, default)).Should().BeNull();
                var visible = await service.GetInProjectAsync(project, known.Id, false, default);
                if (account == owner) visible.Should().NotBeNull();
                else visible.Should().BeNull();
            }
        }
        finally
        {
            await using var drop = admin.CreateCommand($"DROP DATABASE {database} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class RehearsalActorAccessor : IRequestActorAccessor
    {
        public ContextHubRequestActor Current { get; set; } = ContextHubRequestActor.Unrestricted;
    }

    private async Task RehearseAsync(bool adjudicationFirst)
    {
        // A database owned by this isolated testcontainer, never a configured Production target.
        var database = "cache_p5_" + Guid.NewGuid().ToString("N");
        await using var admin = NpgsqlDataSource.Create(environment.PostgresConnectionString!);
        await using (var create = admin.CreateCommand($"CREATE DATABASE {database}"))
            await create.ExecuteNonQueryAsync();
        var connection = new NpgsqlConnectionStringBuilder(environment.PostgresConnectionString!) { Database = database };
        try
        {
            await using var source = NpgsqlDataSource.Create(connection.ConnectionString);
            if (!adjudicationFirst) await PreparePreviousSchemaAsync(source, "055", "052_conversation_adjudication.sql");
            var migrator = new DatabaseMigrationHostedService(source, NullLogger<DatabaseMigrationHostedService>.Instance);
            await migrator.StartAsync(default);
            await using var beforeCommand = source.CreateCommand("SELECT revision FROM cache_scope_revisions WHERE scope = 'global'");
            var before = (long)(await beforeCommand.ExecuteScalarAsync())!;
            await migrator.StartAsync(default);
            await migrator.StartAsync(default);
            (await beforeCommand.ExecuteScalarAsync()).Should().Be(before);
            await using var receipts = source.CreateCommand("SELECT count(*) FROM schema_migrations WHERE name ~ '^05[2345]_'");
            (await receipts.ExecuteScalarAsync()).Should().Be(4L);
            await using var sourceVersionReceipt = source.CreateCommand("SELECT count(*) FROM schema_migrations WHERE name = '076_conversation_adjudication_source_version.sql'");
            (await sourceVersionReceipt.ExecuteScalarAsync()).Should().Be(1L);
            await using var guards = source.CreateCommand("""
                SELECT count(*) FROM pg_trigger
                WHERE tgname IN ('conversation_adjudications_append_only', 'capture_cache_revision')
                  AND NOT tgisinternal;
                """);
            (await guards.ExecuteScalarAsync()).Should().Be(8L);
            // Empty databases have no business insights. Verify the trigger definition and
            // immutable function instead of manufacturing unrelated business governance rows.
            await using var definition = source.CreateCommand("SELECT pg_get_functiondef('reject_conversation_adjudication_change()'::regprocedure)");
            ((string)(await definition.ExecuteScalarAsync())!).Should().Contain("append-only");
        }
        finally
        {
            await using var drop = admin.CreateCommand($"DROP DATABASE {database} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task PreparePreviousSchemaAsync(NpgsqlDataSource source, string lastVersion, string? excluded = null)
    {
        await using (var ledger = source.CreateCommand("CREATE TABLE schema_migrations(name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())"))
            await ledger.ExecuteNonQueryAsync();

        const string migrationNamespace = ".Sql.Migrations.";
        var assembly = typeof(DatabaseMigrationHostedService).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames()
                     .Where(x => x.Contains(migrationNamespace, StringComparison.Ordinal) && x.EndsWith(".sql", StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            var name = resource[(resource.LastIndexOf(migrationNamespace, StringComparison.Ordinal) + migrationNamespace.Length)..];
            // The production migrator will apply everything after this isolated baseline.
            if (string.CompareOrdinal(name[..3], lastVersion) > 0 || name == excluded) continue;
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            await ApplyAsync(source, name, await reader.ReadToEndAsync());
        }
    }

    private static async Task ApplyAsync(NpgsqlDataSource source, string name, string sql)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var apply = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = 300 };
        await apply.ExecuteNonQueryAsync();
        await using var receipt = new NpgsqlCommand("INSERT INTO schema_migrations(name) VALUES (@name)", connection, transaction);
        receipt.Parameters.AddWithValue("name", name);
        await receipt.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }
}
