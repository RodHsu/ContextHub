using System.Collections.Concurrent;
using System.Data.Common;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class DashboardOperationsStorageEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Operations_storage_reads_one_object_aggregate_and_preserves_scoped_totals()
    {
        const int chunkSize = 65536;
        var suffix = Guid.NewGuid().ToString("N");
        var project = $"storage-{suffix}";
        var otherProject = $"storage-other-{suffix}";
        var emptyProject = $"storage-empty-{suffix}";
        var now = DateTimeOffset.UtcNow;
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var tenant = new Tenant { Slug = project, DisplayName = "Synthetic Operations storage tenant" };
        var foreignTenant = new Tenant { Slug = $"storage-foreign-{suffix}", DisplayName = "Synthetic foreign tenant" };
        db.Tenants.AddRange(tenant, foreignTenant);
        await db.SaveChangesAsync();
        var admin = new TenantUser { TenantId = tenant.Id, Username = "storage-admin", Role = TenantUserRole.Admin };
        var foreign = new TenantUser { TenantId = foreignTenant.Id, Username = "storage-foreign" };
        db.TenantUsers.AddRange(admin, foreign);
        await db.SaveChangesAsync();

        var ready = AddObject(admin, project, 3_000_000_000, ManagedObjectState.Ready);
        AddObject(admin, project.ToUpperInvariant(), 2, ManagedObjectState.Ready);
        AddObject(admin, project, 4, ManagedObjectState.Staged);
        AddObject(admin, project, 8, ManagedObjectState.Orphaned);
        AddObject(admin, project, 16, ManagedObjectState.Missing);
        AddObject(admin, project, 32, ManagedObjectState.Corrupt);
        AddObject(admin, project, 64, ManagedObjectState.Tombstoned);
        var other = AddObject(admin, otherProject, 128, ManagedObjectState.Ready);
        var foreignObject = AddObject(foreign, project, 256, ManagedObjectState.Ready);
        await db.SaveChangesAsync();

        AddTransfer(ready, ManagedTransferSessionState.Active);
        AddTransfer(ready, ManagedTransferSessionState.Completed);
        AddTransfer(ready, ManagedTransferSessionState.Revoked);
        AddTransfer(ready, ManagedTransferSessionState.Expired);
        AddTransfer(other, ManagedTransferSessionState.Active);
        AddTransfer(foreignObject, ManagedTransferSessionState.Active);
        await db.SaveChangesAsync();

        var token = await security.CreateTokenAsync(new(tenant.Id, admin.Id, "Synthetic Operations storage",
            Scopes: [SecurityScopes.MemoryRead], AllowedProjectIds: [ProjectContext.AllProjectIdsSentinel]), default);
        var reads = new ObjectReadCounter();
        await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.ConfigureDbContext<MemoryDbContext>(options => options.AddInterceptors(reads))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);

        var expected = new DashboardLogicalStorageHealthResult(7, 3_000_000_126, 2, 1, 1, 1, 1, 1, 1, 2);
        (await ReadStorageAsync($"  {project.ToUpperInvariant()}  ")).Should().Be(expected);
        (await ReadStorageAsync(emptyProject)).Should().Be(new DashboardLogicalStorageHealthResult(0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
        (await ReadStorageAsync(ProjectContext.AllProjectIdsSentinel)).Should().Be(expected with
        {
            ObjectCount = 8,
            LogicalBytes = 3_000_000_254,
            Ready = 3,
            ActiveTransfers = 2
        });

        async Task<DashboardLogicalStorageHealthResult> ReadStorageAsync(string projectId)
        {
            var previousReads = reads.Commands.Count;
            var result = await client.GetFromJsonAsync<DashboardOperationsResult>(
                $"/api/dashboard/operations?projectId={Uri.EscapeDataString(projectId)}");
            var objectSql = reads.Commands.Skip(previousReads).Should().ContainSingle().Which;
            objectSql.Should().Contain("sum(").And.Contain("count(");
            return result!.LogicalStorage;
        }

        ManagedObject AddObject(TenantUser owner, string projectId, long bytes, ManagedObjectState state)
        {
            var item = new ManagedObject
            {
                TenantId = owner.TenantId,
                OwnerUserId = owner.Id,
                ProjectId = projectId,
                State = state,
                StorageId = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                PlaintextLength = bytes,
                ChunkCount = (int)((bytes + chunkSize - 1) / chunkSize),
                ChunkSize = chunkSize,
                KeyId = "metadata-fixture",
                WrappedDek = new byte[32],
                WrapNonce = new byte[12],
                WrapTag = new byte[16],
                TombstonedAt = state == ManagedObjectState.Tombstoned ? now : null,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.ManagedObjects.Add(item);
            return item;
        }

        void AddTransfer(ManagedObject content, ManagedTransferSessionState state)
            => db.ManagedTransferSessions.Add(new ManagedTransferSession
            {
                TenantId = content.TenantId,
                OwnerUserId = content.OwnerUserId,
                ProjectId = content.ProjectId,
                ManagedObjectId = content.Id,
                ActorId = admin.Id.ToString("D"),
                CapabilityHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                Operation = ManagedTransferOperation.Download,
                State = state,
                MaxBytes = content.PlaintextLength,
                MaxConcurrency = 1,
                MaxBytesPerSecond = chunkSize,
                ExpiresAt = state == ManagedTransferSessionState.Expired ? now.AddHours(-1) : now.AddHours(1),
                CreatedAt = now.AddHours(-2),
                UpdatedAt = now
            });
    }

    private sealed class ObjectReadCounter : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM managed_objects ", StringComparison.Ordinal))
                Commands.Enqueue(command.CommandText);

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
