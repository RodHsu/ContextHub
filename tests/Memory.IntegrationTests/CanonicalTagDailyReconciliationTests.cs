using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class CanonicalTagDailyReconciliationTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Background_reconciliation_should_use_complete_utc_buckets_and_combine_equivalent_project_spellings()
    {
        var now = new DateTimeOffset(2030, 7, 4, 12, 0, 0, TimeSpan.Zero);
        var firstDay = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-89);
        var firstMidnight = new DateTimeOffset(firstDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var project = $"tag-quality-{Guid.NewGuid():N}";
        var projectAlias = project.ToUpperInvariant();
        var services = environment.GetFactory().Services;
        CanonicalTagDefinition primary;
        CanonicalTagDefinition secondary;
        Guid archivedRowId;
        Guid[] legacyRowIds;

        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var tenant = await db.Tenants.AsNoTracking().SingleAsync(item => item.Slug == "contract-tests");
            var owner = await db.TenantUsers.AsNoTracking().SingleAsync(item => item.Username == "contract-test-admin");
            var otherOwner = new TenantUser
            {
                TenantId = tenant.Id,
                Username = $"owner-{Guid.NewGuid():N}",
                DisplayName = "Synthetic owner",
                Role = TenantUserRole.Member,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.TenantUsers.Add(otherOwner);
            await db.SaveChangesAsync();
            primary = NewDefinition(tenant.Id, owner.Id, project, now);
            secondary = NewDefinition(tenant.Id, otherOwner.Id, project, now);
            db.CanonicalTagDefinitions.AddRange(primary, secondary);
            await db.SaveChangesAsync();

            var priorDay = new CanonicalTagDailyAggregate
            {
                TenantId = primary.TenantId,
                OwnerUserId = primary.OwnerUserId,
                DefinitionId = primary.Id,
                ProjectId = project,
                Day = firstDay.AddDays(-1),
                SearchImpressions = 9,
                UpdatedAt = firstMidnight
            };
            archivedRowId = priorDay.Id;
            var primaryBucket = NewLegacyBucket(primary, project, firstDay, firstMidnight);
            var aliasBucket = NewLegacyBucket(primary, projectAlias, firstDay, firstMidnight);
            legacyRowIds = [primaryBucket.Id, aliasBucket.Id];
            db.CanonicalTagDailyAggregates.AddRange(priorDay, primaryBucket, aliasBucket);
            db.CanonicalTagTelemetryEvents.AddRange(
                NewEvent(primary, project, firstMidnight.AddHours(-1), CanonicalTagTelemetryKind.SearchImpression),
                NewEvent(primary, project, firstMidnight, CanonicalTagTelemetryKind.SearchImpression),
                NewEvent(primary, projectAlias, firstMidnight.AddHours(10), CanonicalTagTelemetryKind.SearchImpression),
                NewEvent(primary, projectAlias, firstMidnight.AddHours(11), CanonicalTagTelemetryKind.Selection),
                NewEvent(secondary, project, firstMidnight, CanonicalTagTelemetryKind.FilterUse),
                NewEvent(secondary, projectAlias, firstMidnight.AddHours(10), CanonicalTagTelemetryKind.Rejection));
            await db.SaveChangesAsync();
        }

        await ReconcileAsync();
        var first = await ReadRowsAsync();
        var archived = first.Should().ContainSingle(row => row.Day == firstDay.AddDays(-1)).Subject;
        archived.Id.Should().Be(archivedRowId);
        archived.SearchImpressions.Should().Be(9);
        archived.UpdatedAt.Should().Be(firstMidnight);

        var ownerBuckets = first.Where(row => row.DefinitionId == primary.Id && row.Day == firstDay).ToArray();
        ownerBuckets.Select(row => row.Id).Should().BeEquivalentTo(legacyRowIds);
        ownerBuckets.Should().OnlyContain(row => row.OwnerUserId == primary.OwnerUserId);
        ownerBuckets.Select(row => row.ProjectId).Should().BeEquivalentTo(new[] { project, projectAlias });
        var ownerBucket = ownerBuckets.Should().ContainSingle(row => row.SearchImpressions > 0).Subject;
        ownerBucket.SearchImpressions.Should().Be(2);
        ownerBucket.Selections.Should().Be(1);
        ownerBucket.Rejections.Should().Be(0);
        var redundantBucket = ownerBuckets.Single(row => row.Id != ownerBucket.Id);
        (redundantBucket.SearchImpressions, redundantBucket.Selections, redundantBucket.FilterUses,
            redundantBucket.Rejections, redundantBucket.Mismatches).Should().Be((0L, 0L, 0L, 0L, 0L));

        var otherBucket = first.Should().ContainSingle(row => row.DefinitionId == secondary.Id && row.Day == firstDay).Subject;
        otherBucket.OwnerUserId.Should().Be(secondary.OwnerUserId);
        ProjectContext.Matches(otherBucket.ProjectId, project).Should().BeTrue();
        otherBucket.SearchImpressions.Should().Be(0);
        otherBucket.FilterUses.Should().Be(1);
        otherBucket.Selections.Should().Be(0);
        otherBucket.Rejections.Should().Be(1);
        first.Should().HaveCount(4);

        await ReconcileAsync();
        var replayed = await ReadRowsAsync();
        replayed.Should().BeEquivalentTo(first);

        var manualDay = firstDay.AddDays(1);
        var manualMidnight = firstMidnight.AddDays(1);
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var admin = await db.TenantUsers.AsNoTracking().SingleAsync(item => item.Id == primary.OwnerUserId);
            var actors = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
            actors.Current = new(admin.TenantId, admin.Id, admin.Username, admin.Role, [SecurityScopes.SecurityManage], [project], true);
            var otherOwnerEvent = NewEvent(primary, projectAlias, manualMidnight, CanonicalTagTelemetryKind.Rejection);
            otherOwnerEvent.OwnerUserId = secondary.OwnerUserId;
            db.CanonicalTagTelemetryEvents.AddRange(
                NewEvent(primary, project, manualMidnight, CanonicalTagTelemetryKind.SearchImpression), otherOwnerEvent);
            await db.SaveChangesAsync();

            var manual = new CanonicalTagGovernanceService(db, actors, new FixedClock(now));
            await manual.ReconcileAsync(projectAlias, manualDay, CancellationToken.None);
        }

        var afterManual = await ReadRowsAsync();
        var manualBuckets = afterManual.Where(row => row.DefinitionId == primary.Id && row.Day == manualDay).ToArray();
        manualBuckets.Should().HaveCount(2);
        var manualPrimary = manualBuckets.Should().ContainSingle(row => row.OwnerUserId == primary.OwnerUserId).Subject;
        (manualPrimary.SearchImpressions, manualPrimary.Rejections).Should().Be((1L, 0L));
        var manualSecondary = manualBuckets.Should().ContainSingle(row => row.OwnerUserId == secondary.OwnerUserId).Subject;
        (manualSecondary.SearchImpressions, manualSecondary.Rejections).Should().Be((0L, 1L));

        await ReconcileAsync();
        (await ReadRowsAsync()).Should().BeEquivalentTo(afterManual);

        async Task ReconcileAsync()
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var reconciler = new CanonicalTagBackgroundReconciler(db, new FixedClock(now));
            await reconciler.RunAsync(CancellationToken.None);
        }

        async Task<CanonicalTagDailyAggregate[]> ReadRowsAsync()
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            return await db.CanonicalTagDailyAggregates.AsNoTracking()
                .Where(row => row.DefinitionId == primary.Id || row.DefinitionId == secondary.Id)
                .ToArrayAsync();
        }
    }

    private static CanonicalTagDefinition NewDefinition(Guid tenantId, Guid ownerId, string project, DateTimeOffset now) => new()
    {
        TenantId = tenantId,
        OwnerUserId = ownerId,
        ProjectId = project,
        CanonicalName = "database",
        NormalizedName = "database",
        CreatedAt = now,
        UpdatedAt = now
    };

    private static CanonicalTagDailyAggregate NewLegacyBucket(
        CanonicalTagDefinition definition, string project, DateOnly day, DateTimeOffset timestamp) => new()
        {
            TenantId = definition.TenantId,
            OwnerUserId = definition.OwnerUserId,
            DefinitionId = definition.Id,
            ProjectId = project,
            Day = day,
            SearchImpressions = 3,
            Selections = 4,
            UpdatedAt = timestamp
        };

    private static CanonicalTagTelemetryEvent NewEvent(
        CanonicalTagDefinition definition, string project, DateTimeOffset timestamp, CanonicalTagTelemetryKind kind) => new()
        {
            TenantId = definition.TenantId,
            OwnerUserId = definition.OwnerUserId,
            DefinitionId = definition.Id,
            ProjectId = project,
            CreatedAt = timestamp,
            Kind = kind,
            ReasonCode = CanonicalTagReasonCodes.SearchCandidateShown,
            ResourceType = "Skill",
            ActorType = "Test"
        };

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class DockerRequiredFactAttribute : FactAttribute
    {
        public DockerRequiredFactAttribute()
        {
            if (!DockerTestGate.Current.IsAvailable) Skip = DockerTestGate.Current.Reason;
        }
    }
}
