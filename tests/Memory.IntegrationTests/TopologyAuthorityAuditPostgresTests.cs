using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class TopologyAuthorityAuditPostgresTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Topology_authority_audit_should_identify_the_edge_and_exclude_rejected_writes()
    {
        var parent = $"topology-audit-parent-{Guid.NewGuid():N}";
        var child = $"topology-audit-child-{Guid.NewGuid():N}";
        var request = new TopologyEdgeUpsertRequest(parent, child, "synthetic-organization", true, 0);
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await LoadFixtureOwnerAsync(db);
        SetOwner(scope.ServiceProvider, owner, parent, child);
        var store = scope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();

        var added = await store.UpsertTopologyEdgeAsync(request, default);
        var edge = await db.ProjectHierarchies.AsNoTracking().SingleAsync(row => row.ChildProjectId == child);
        added.Revision.Should().Be(1);
        edge.OwnerUserId.Should().Be(owner.Id);

        var stale = () => store.UpsertTopologyEdgeAsync(request with { AuthorizationInheritable = false }, default);
        await stale.Should().ThrowAsync<DbUpdateConcurrencyException>();
        var cycle = () => store.UpsertTopologyEdgeAsync(new(child, parent, "synthetic-repository", true, 0), default);
        await cycle.Should().ThrowAsync<InvalidOperationException>().WithMessage("*topology contains a cycle*");

        var priorEvents = await EdgeEvents(db, parent, child).ToArrayAsync();
        AssertEvent(priorEvents.Should().ContainSingle().Which, owner, edge.Id, child, "Added", 1, null, true);
        (await db.ProjectHierarchies.AsNoTracking().AnyAsync(row => row.ChildProjectId == parent)).Should().BeFalse();
        var afterRejection = await db.ProjectHierarchies.AsNoTracking().SingleAsync(row => row.Id == edge.Id);
        afterRejection.AuthorizationInheritable.Should().BeTrue();
        afterRejection.Revision.Should().Be(1);
        (await db.ProjectSecurityRevisions.AsNoTracking().AnyAsync(row => row.ProjectId == parent)).Should().BeFalse();
        (await db.ProjectSecurityRevisions.AsNoTracking().SingleAsync(row => row.ProjectId == child)).TopologyRevision.Should().Be(1);

        await store.UpsertTopologyEdgeAsync(request with { AuthorizationInheritable = false, ExpectedRevision = added.Revision }, default);
        var persisted = await db.ProjectHierarchies.AsNoTracking().SingleAsync(row => row.ChildProjectId == child);
        persisted.Id.Should().Be(edge.Id);
        persisted.AuthorizationInheritable.Should().BeFalse();
        persisted.Revision.Should().Be(2);
        (await db.ProjectSecurityRevisions.AsNoTracking().SingleAsync(row => row.ProjectId == child)).TopologyRevision.Should().Be(2);
        var events = await EdgeEvents(db, parent, child).ToArrayAsync();
        events.Should().HaveCount(2);
        events[0].Id.Should().Be(priorEvents[0].Id);
        AssertEvent(events[1], owner, edge.Id, child, "Modified", 2, true, false);
    }

    [DockerRequiredFact]
    public async Task Topology_authority_audit_failure_should_roll_back_the_edge_and_its_revision()
    {
        const string failure = "TOPOLOGY_AUDIT_FIXTURE_FAILURE";
        var parent = $"topology-audit-parent-{Guid.NewGuid():N}";
        var child = $"topology-audit-child-{Guid.NewGuid():N}";
        var request = new TopologyEdgeUpsertRequest(parent, child, "synthetic-organization", true, 0);
        var services = environment.GetFactory().Services;
        using var fixtureScope = services.CreateScope();
        var db = fixtureScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await LoadFixtureOwnerAsync(db);
        SetOwner(fixtureScope.ServiceProvider, owner, parent, child);
        var store = fixtureScope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
        var added = await store.UpsertTopologyEdgeAsync(request, default);
        var edgeId = await db.ProjectHierarchies.AsNoTracking().Where(row => row.ChildProjectId == child)
            .Select(row => row.Id).SingleAsync();
        var disable = request with { AuthorizationInheritable = false, ExpectedRevision = added.Revision };
        // Intercept only the audit insert for this synthetic edge in the isolated database.
        var name = $"topology_audit_fault_{Guid.NewGuid():N}";
        var installFault = $$"""
            CREATE FUNCTION audit.{{name}}() RETURNS trigger LANGUAGE plpgsql AS $fixture$
            BEGIN
                IF NEW.aggregate_type = 'ProjectHierarchy' AND NEW.aggregate_id = '{{edgeId:D}}' THEN
                    RAISE EXCEPTION '{{failure}}';
                END IF;
                RETURN NEW;
            END;
            $fixture$;
            CREATE TRIGGER {{name}} BEFORE INSERT ON audit.authority_outbox_events
                FOR EACH ROW EXECUTE FUNCTION audit.{{name}}();
            """;
        await db.Database.ExecuteSqlRawAsync(installFault);
        try
        {
            using var rejectedScope = services.CreateScope();
            SetOwner(rejectedScope.ServiceProvider, owner, parent, child);
            var rejectedWriter = rejectedScope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => rejectedWriter.UpsertTopologyEdgeAsync(disable, default));
            Assert.Equal(failure, Assert.IsType<PostgresException>(error.InnerException).MessageText);

            var persisted = await db.ProjectHierarchies.AsNoTracking().SingleAsync(row => row.Id == edgeId);
            persisted.AuthorizationInheritable.Should().BeTrue();
            persisted.Revision.Should().Be(1);
            (await db.ProjectSecurityRevisions.AsNoTracking().SingleAsync(row => row.ProjectId == child)).TopologyRevision.Should().Be(1);
            var unchanged = await EdgeEvents(db, parent, child).SingleAsync();
            AssertEvent(unchanged, owner, edgeId, child, "Added", 1, null, true);
        }
        finally
        {
            var removeFault = $"DROP TRIGGER {name} ON audit.authority_outbox_events; DROP FUNCTION audit.{name}();";
            await db.Database.ExecuteSqlRawAsync(removeFault);
        }

        var retried = await store.UpsertTopologyEdgeAsync(disable, default);
        retried.Revision.Should().Be(2);
        var events = await EdgeEvents(db, parent, child).ToArrayAsync();
        events.Should().HaveCount(2);
        AssertEvent(events[1], owner, edgeId, child, "Modified", 2, true, false);
    }

    private static IQueryable<AuthorityOutboxEvent> EdgeEvents(MemoryDbContext db, string parent, string child)
        => db.AuthorityOutboxEvents.AsNoTracking()
            .Where(row => row.AggregateType == nameof(ProjectHierarchy) && (row.ProjectId == parent || row.ProjectId == child))
            .OrderBy(row => row.Sequence);

    private static Task<TenantUser> LoadFixtureOwnerAsync(MemoryDbContext db)
        => db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");

    private static void SetOwner(IServiceProvider services, TenantUser owner, params string[] projects)
    {
        services.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
            owner.TenantId, owner.Id, owner.Username, owner.Role, [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite],
            projects, IsAuthenticated: true);
    }

    private static void AssertEvent(AuthorityOutboxEvent audit, TenantUser owner, Guid edgeId, string child,
        string operation, long revision, bool? priorState, bool currentState)
    {
        audit.TenantId.Should().Be(owner.TenantId);
        audit.ProjectId.Should().Be(child);
        audit.Category.Should().Be("Authorization");
        audit.AggregateType.Should().Be(nameof(ProjectHierarchy));
        audit.AggregateId.Should().Be(edgeId.ToString("D"));
        audit.EventType.Should().Be(operation);
        audit.AuthorityRevision.Should().Be(revision);
        audit.SecurityCritical.Should().BeTrue();
        using var payload = JsonDocument.Parse(audit.PayloadJson);
        var data = payload.RootElement;
        data.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(
            new[] { "schemaVersion", "previousRevision", "previousAuthorizationInheritable", "authorizationInheritable" });
        data.GetProperty("schemaVersion").GetString().Should().Be("1.0");
        data.GetProperty("previousRevision").GetInt64().Should().Be(revision - 1);
        var prior = data.GetProperty("previousAuthorizationInheritable");
        if (priorState is { } value)
            prior.GetBoolean().Should().Be(value);
        else
            prior.ValueKind.Should().Be(JsonValueKind.Null);
        data.GetProperty("authorizationInheritable").GetBoolean().Should().Be(currentState);
    }
}
