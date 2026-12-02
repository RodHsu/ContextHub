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

public sealed class CanonicalTagQualityQueryTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Quality_windows_should_group_in_postgresql_and_preserve_scope_at_registry_scale()
    {
        const int tagCount = 2_101;
        const long scale = 30_000_000;
        var clock = new FixedClock(new DateTimeOffset(2031, 3, 31, 1, 40, 0, TimeSpan.FromHours(8)));
        var now = clock.UtcNow.ToUniversalTime();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var project = $"quality-scale-{Guid.NewGuid():N}";
        var alias = project.ToUpperInvariant();
        var services = environment.GetFactory().Services;
        CanonicalTagDefinition[] visible;
        Guid[] unavailableNames;
        TenantUser reader;

        await using (var seed = services.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var admin = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
            reader = NewMember(admin.TenantId, now);
            var foreignTenant = new Tenant
            {
                Slug = $"quality-tenant-{Guid.NewGuid():N}",
                DisplayName = "Quality fixture",
                CreatedAt = now,
                UpdatedAt = now
            };
            var foreignOwner = NewMember(foreignTenant.Id, now);
            db.Tenants.Add(foreignTenant);
            db.TenantUsers.AddRange(reader, foreignOwner);
            await db.SaveChangesAsync();

            visible = Enumerable.Range(0, tagCount).Select(index => Definition(reader, project, $"tag-{index}")).ToArray();
            var hidden = new[]
            {
                Definition(admin, project, "other-owner"),
                Definition(reader, project + "-adjacent", "other-project"),
                Definition(foreignOwner, project, "other-tenant")
            };
            db.CanonicalTagDefinitions.AddRange(visible.Concat(hidden));
            await db.SaveChangesAsync();
            unavailableNames = hidden.Select(tag => tag.Id).ToArray();

            var offsets = new[] { 0, -6, -29, -89 };
            db.CanonicalTagDailyAggregates.AddRange(visible.SelectMany((tag, index) => offsets.Select((offset, dayIndex) =>
                Bucket(tag, dayIndex % 2 == 0 ? project : alias, today.AddDays(offset), index == 0 ? scale : index == 1 ? 0 : 1))));
            db.CanonicalTagDailyAggregates.AddRange(hidden.Select(tag => Bucket(tag, tag.ProjectId, today, scale)));
            foreach (var tag in hidden)
            {
                // Preserve readable historical metrics when the definition itself is outside the reader scope.
                var metric = Bucket(tag, project, today.AddDays(-1), 1);
                metric.TenantId = reader.TenantId;
                metric.OwnerUserId = reader.Id;
                db.CanonicalTagDailyAggregates.Add(metric);
            }
            db.CanonicalTagDailyAggregates.AddRange(
                Bucket(visible[0], alias, today.AddDays(-90), scale),
                Bucket(visible[0], project, today.AddDays(1), scale));
            await db.SaveChangesAsync();
        }

        await using var scope = services.CreateAsyncScope();
        var interceptor = new CaptureQualityQuery();
        var options = new DbContextOptionsBuilder<MemoryDbContext>(
                scope.ServiceProvider.GetRequiredService<DbContextOptions<MemoryDbContext>>())
            .AddInterceptors(interceptor).Options;
        await using var readDb = new MemoryDbContext(options);
        var actors = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        actors.Current = new(reader.TenantId, reader.Id, reader.Username, reader.Role, [SecurityScopes.MemoryRead], [project], true);
        var service = new CanonicalTagGovernanceService(readDb, actors, clock);

        foreach (var (days, includedBuckets) in new[] { (7, 2), (30, 3), (90, 4) })
        {
            interceptor.Commands.Clear();
            var results = await service.GetQualityAsync(alias, days, 20, CancellationToken.None);

            results.Select(row => row.DefinitionId).Should().BeEquivalentTo(visible.Select(tag => tag.Id).Concat(unavailableNames));
            results.Should().OnlyContain(row => row.Days == days);
            results.Where(row => unavailableNames.Contains(row.DefinitionId)).Should().OnlyContain(row =>
                row.CanonicalName == null && row.Impressions == 100);
            var visibleLabels = results.Where(row => row.CanonicalName is not null)
                .ToDictionary(row => row.DefinitionId, row => row.CanonicalName);
            visibleLabels.Should().BeEquivalentTo(visible.ToDictionary(tag => tag.Id, tag => tag.CanonicalName));
            var mature = results.Single(row => row.DefinitionId == visible[0].Id);
            (mature.Impressions, mature.FilterUses, mature.Selections, mature.Rejections, mature.Mismatches).Should().Be(
                (100 * scale * includedBuckets, 4 * scale * includedBuckets, 2 * scale * includedBuckets,
                    2 * scale * includedBuckets, 20 * scale * includedBuckets));
            (mature.SelectionRate, mature.RejectionRate, mature.MismatchRate, mature.PrecisionProxy).Should().Be((0.02m, 0.5m, 0.2m, 0.008m));
            mature.MeetsGovernanceThreshold.Should().BeTrue();
            mature.Signals.Should().Equal(CanonicalTagReasonCodes.HighImpressionLowSelection,
                CanonicalTagReasonCodes.Overbroad, CanonicalTagReasonCodes.TaxonomyConflict);
            var unused = results.Single(row => row.DefinitionId == visible[1].Id);
            unused.Impressions.Should().Be(0);
            unused.MeetsGovernanceThreshold.Should().BeFalse();
            unused.Signals.Should().Equal(CanonicalTagReasonCodes.StaleUnused);

            readDb.ChangeTracker.Entries<CanonicalTagDailyAggregate>().Should().BeEmpty();
            interceptor.Commands.Should().ContainSingle().Subject.ToUpperInvariant().Should().Contain("GROUP BY").And.Contain("SUM(");
        }

        CanonicalTagDefinition Definition(TenantUser owner, string projectId, string name) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = projectId,
            CanonicalName = name,
            NormalizedName = name,
            CreatedAt = now,
            UpdatedAt = now
        };

        CanonicalTagDailyAggregate Bucket(CanonicalTagDefinition tag, string spelling, DateOnly day, long multiplier) => new()
        {
            TenantId = tag.TenantId,
            OwnerUserId = tag.OwnerUserId,
            ProjectId = spelling,
            DefinitionId = tag.Id,
            Day = day,
            SearchImpressions = 100 * multiplier,
            FilterUses = 4 * multiplier,
            Selections = 2 * multiplier,
            Rejections = 2 * multiplier,
            Mismatches = 20 * multiplier,
            UpdatedAt = now
        };
    }

    private static TenantUser NewMember(Guid tenantId, DateTimeOffset now) => new()
    {
        TenantId = tenantId,
        Username = $"quality-member-{Guid.NewGuid():N}",
        DisplayName = "Quality reader fixture",
        Role = TenantUserRole.Member,
        CreatedAt = now,
        UpdatedAt = now
    };

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class CaptureQualityQuery : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("canonical_tag_daily_aggregates", StringComparison.OrdinalIgnoreCase))
                Commands.Add(command.CommandText);

            return ValueTask.FromResult(result);
        }
    }

    private sealed class DockerRequiredFactAttribute : FactAttribute
    {
        public DockerRequiredFactAttribute()
        {
            if (!DockerTestGate.Current.IsAvailable) Skip = DockerTestGate.Current.Reason;
        }
    }
}
