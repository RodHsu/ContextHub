using System.Data.Common;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class DashboardBackgroundRunProjectDiscoveryTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Operations_seeks_raw_history_projects_with_the_original_tenant_and_picker_scope()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var tenantId = Guid.NewGuid();
        var foreignTenantId = Guid.NewGuid();
        var runOnlyProject = $"history-{Guid.NewGuid():N}";
        var otherProject = $"{runOnlyProject}-other";
        var foreignProject = $"{runOnlyProject}-foreign";
        var systemProject = $"{runOnlyProject}-system";
        var rawProjects = new[] { string.Empty, runOnlyProject, runOnlyProject.ToUpperInvariant(), otherProject };
        var now = DateTimeOffset.UtcNow;

        var writer = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        writer.PlatformBackgroundRuns.AddRange(rawProjects.Select(project => Run(tenantId, project, now))
            .Concat(Enumerable.Repeat(runOnlyProject, 40).Select(project => Run(tenantId, project, now)))
            .Append(Run(foreignTenantId, foreignProject, now))
            .Append(Run(null, systemProject, now)));
        await writer.SaveChangesAsync();

        var probe = new BackgroundRunReadProbe();
        var options = new DbContextOptionsBuilder<MemoryDbContext>(
                scope.ServiceProvider.GetRequiredService<DbContextOptions<MemoryDbContext>>())
            .AddInterceptors(probe)
            .Options;
        await using var reader = new MemoryDbContext(options);
        var service = ActivatorUtilities.CreateInstance<DashboardQueryService>(scope.ServiceProvider, reader);
        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        actorAccessor.Current = new ContextHubRequestActor(
            tenantId, Guid.NewGuid(), "history-reader", TenantUserRole.Member,
            [SecurityScopes.MemoryRead], [runOnlyProject], IsAuthenticated: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var raw = await reader.GetTenantBackgroundRunProjectIdsAsync(tenantId, deadline.Token);
        raw.Should().BeEquivalentTo(rawProjects);
        var selected = await service.GetOperationsAsync(runOnlyProject, deadline.Token);
        var all = await service.GetOperationsAsync(ProjectContext.AllProjectIdsSentinel, deadline.Token);
        selected.KnownProjectIds.Should().Equal(all.KnownProjectIds);
        selected.KnownProjectIds.Should().HaveCount(2);
        selected.KnownProjectIds.Any(project => ProjectContext.Matches(project, runOnlyProject)).Should().BeTrue();
        selected.KnownProjectIds.Should().Contain(otherProject);
        selected.KnownProjectIds.Should().NotContain(new[] { foreignProject, systemProject, string.Empty });

        actorAccessor.Current = actorAccessor.Current with { TenantId = Guid.NewGuid() };
        var empty = await service.GetOperationsAsync(null, deadline.Token);
        empty.KnownProjectIds.Should().BeEmpty();
        probe.Reads.Select(read => read.TenantId).Should().Equal(tenantId, tenantId, tenantId, actorAccessor.Current.TenantId!.Value);
        foreach (var read in probe.Reads)
        {
            read.Sql.Should().Contain("CROSS JOIN LATERAL")
                .And.Contain("run.project_id > previous.project_id")
                .And.NotContain("SELECT DISTINCT");
            read.Sql.Should().NotContain(read.TenantId.ToString());
            read.Token.Should().Be(deadline.Token);
        }

        actorAccessor.Current = ContextHubRequestActor.Unrestricted;
        var unrestricted = await service.GetOperationsAsync(null, deadline.Token);
        unrestricted.KnownProjectIds.Should().Contain(new[] { otherProject, foreignProject, systemProject });
        probe.Reads.Should().HaveCount(4);
    }

    private static PlatformBackgroundRun Run(Guid? tenantId, string projectId, DateTimeOffset now) => new()
    {
        TenantId = tenantId,
        ProjectId = projectId,
        JobType = "history-fixture",
        ScopeKey = Guid.NewGuid().ToString("N"),
        Mode = PlatformBackgroundMode.Incremental,
        Status = PlatformBackgroundRunStatus.Completed,
        EligibleAt = now,
        CreatedAt = now,
        UpdatedAt = now,
        CompletedAt = now
    };

    private sealed class BackgroundRunReadProbe : DbCommandInterceptor
    {
        public List<(string Sql, Guid TenantId, CancellationToken Token)> Reads { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("WITH RECURSIVE projects(project_id)", StringComparison.Ordinal))
            {
                var tenant = command.Parameters.Cast<DbParameter>().Should().ContainSingle().Which;
                Reads.Add((command.CommandText, (Guid)tenant.Value!, cancellationToken));
            }

            return ValueTask.FromResult(result);
        }
    }
}
