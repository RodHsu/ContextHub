using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class TopologyImpactCoverageEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    private const string Route = "/api/projects/hierarchy/impact-preview/coverage";
    private const string ApplyRoute = "/api/projects/hierarchy/impact-preview/apply";

    [DockerRequiredFact]
    public async Task Coverage_reports_owner_and_tenant_impact_without_exposing_authority_rows()
    {
        var factory = environment.GetFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var fixture = Guid.NewGuid().ToString("N");
        var parent = $"coverage-parent-{fixture}";
        var child = $"coverage-child/{fixture}";
        var leaf = $"coverage-leaf-{fixture}";
        var peer = new TenantUser
        {
            TenantId = owner.TenantId,
            Username = $"coverage-member-{fixture}",
            DisplayName = "Synthetic coverage peer",
            Role = TenantUserRole.Member,
            Status = TenantUserStatus.Active
        };
        db.TenantUsers.Add(peer);
        await db.SaveChangesAsync();

        string[] allProjects = [ProjectContext.AllProjectIdsSentinel];
        string[] fixtureProjects = [parent, child, leaf];
        string[] capabilities = [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.DashboardActAs];
        var actors = services.GetRequiredService<IRequestActorAccessor>();
        var store = services.GetRequiredService<IPlatformFoundationStore>();
        actors.Current = new(owner.TenantId, owner.Id, owner.Username, owner.Role, capabilities, [], IsAuthenticated: true);
        var target = await store.UpsertTopologyEdgeAsync(new(parent, child, "discussion", true, 0), default);
        await store.UpsertTopologyEdgeAsync(new(child, leaf, "repository", true, 0), default);
        var rule = new AuthorizationRuleUpsertRequest(Guid.NewGuid(), parent, "*", "download", AuthorizationEffect.Allow, "fixture-owner-rule", 0);
        await store.UpsertPolicyAsync(rule, default);
        await services.GetRequiredService<IProjectDiscussionService>().SetChildrenAsync(new(parent, []), default);

        actors.Current = new(peer.TenantId, peer.Id, peer.Username, peer.Role, capabilities, [], IsAuthenticated: true);
        await store.UpsertTopologyEdgeAsync(new(parent, child, "discussion", true, 0), default);
        var expectedEdges = await ReadEdgesAsync();
        var expectedAudit = await ReadAuditAsync();
        var request = new TopologyImpactCoverageRequest(parent, child, "discussion", target.Revision);

        using var dashboard = await CreateClientAsync(owner, allProjects, interactive: true);
        using var response = await dashboard.PostAsJsonAsync(Route, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.EnumerateObject().Select(property => property.Name).Should()
            .BeEquivalentTo(["revision", "owner", "tenant", "previewToken", "previewExpiresAt"]);
        var result = json.RootElement.Deserialize<TopologyImpactCoverageResult>(JsonSerializerOptions.Web);
        result!.Revision.Should().Be(target.Revision);
        result.Owner.Should().Be(new TopologyImpactCoverageScope(2, 2, 0, 2));
        result.Tenant.Should().Be(new TopologyImpactCoverageScope(2, 2, 0, 0));
        result.PreviewToken.Should().NotBeNullOrWhiteSpace();
        result.PreviewExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);

        using var stale = await dashboard.PostAsJsonAsync(Route, request with { ExpectedRevision = target.Revision + 1 });
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync()).Should().Contain(SafeEditConflictCodes.StaleReadVersion).And.NotContain("currentRevision");

        using var missing = await dashboard.PostAsJsonAsync(Route, request with { Dimension = "absent" });
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await missing.Content.ReadAsStringAsync()).Should().BeEmpty();

        using var direct = await CreateClientAsync(owner, allProjects, interactive: false);
        using var limited = await CreateClientAsync(owner, fixtureProjects, interactive: true);
        using var member = await CreateClientAsync(peer, allProjects, interactive: true);
        foreach (var caller in new[] { direct, limited, member })
        {
            using var forbidden = await caller.PostAsJsonAsync(Route, request);
            forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await forbidden.Content.ReadAsStringAsync()).Should().BeEmpty();
        }

        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;
        using var challenge = await anonymous.PostAsJsonAsync(Route, request);
        challenge.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ReadEdgesAsync()).Should().BeEquivalentTo(expectedEdges);
        (await ReadAuditAsync()).Should().BeEquivalentTo(expectedAudit);

        var apply = new TopologyImpactApplyRequest(parent, child, "discussion", target.Revision, result.PreviewToken!);
        using var secondSession = await CreateClientAsync(owner, allProjects, interactive: true);
        using var otherSession = await secondSession.PostAsJsonAsync(ApplyRoute, apply);
        otherSession.StatusCode.Should().Be(HttpStatusCode.Conflict);

        actors.Current = new(owner.TenantId, owner.Id, owner.Username, owner.Role, capabilities, [], IsAuthenticated: true);
        await store.UpsertPolicyAsync(rule with { ExpectedRevision = 1, EvidenceRef = "fixture-revised-owner-rule" }, default);
        var auditBeforeApply = await ReadAuditAsync();
        using var expiredSnapshot = await dashboard.PostAsJsonAsync(ApplyRoute, apply);
        expiredSnapshot.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadEdgesAsync()).Should().BeEquivalentTo(expectedEdges);
        (await ReadAuditAsync()).Should().BeEquivalentTo(auditBeforeApply);

        using var renewed = await dashboard.PostAsJsonAsync(Route, request);
        renewed.StatusCode.Should().Be(HttpStatusCode.OK);
        var renewedPreview = await renewed.Content.ReadFromJsonAsync<TopologyImpactCoverageResult>();
        renewedPreview!.Owner.Should().Be(result.Owner);
        renewedPreview.Tenant.Should().Be(result.Tenant);
        var approved = apply with { PreviewToken = renewedPreview.PreviewToken! };
        var submissions = await Task.WhenAll(dashboard.PostAsJsonAsync(ApplyRoute, approved), dashboard.PostAsJsonAsync(ApplyRoute, approved));
        using var first = submissions[0];
        using var second = submissions[1];
        submissions.Select(item => item.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        var appliedResponse = submissions.Single(item => item.StatusCode == HttpStatusCode.OK);
        appliedResponse.Headers.CacheControl!.NoStore.Should().BeTrue();
        var applied = await appliedResponse.Content.ReadFromJsonAsync<TopologyImpactApplyResult>();
        applied!.Revision.Should().Be(target.Revision + 1);
        applied.AuthorizationInheritable.Should().BeFalse();

        var afterApply = await ReadEdgesAsync();
        afterApply.Should().HaveCount(expectedEdges.Length);
        afterApply.Should().ContainSingle(edge => edge.Id == expectedEdges.Single(row =>
            row.ChildProjectId == child && row.OwnerUserId == owner.Id).Id && !edge.AuthorizationInheritable && edge.Revision == applied.Revision);
        afterApply.Should().ContainSingle(edge => edge.ChildProjectId == child && edge.OwnerUserId == peer.Id && edge.AuthorizationInheritable);
        var newAuditIds = (await ReadAuditAsync()).Except(auditBeforeApply).ToArray();
        var edgeAuditIds = await db.AuthorityOutboxEvents.AsNoTracking()
            .Where(row => newAuditIds.Contains(row.Id) && row.AggregateType == nameof(ProjectHierarchy))
            .Select(row => row.Id).ToArrayAsync();
        edgeAuditIds.Should().ContainSingle().Which.Should().Be(applied.AuditId);
        var audit = await db.AuthorityOutboxEvents.AsNoTracking().SingleAsync(row => row.Id == applied.AuditId);
        audit.AuthorityRevision.Should().Be(applied.Revision);
        audit.EventType.Should().Be("Modified");

        async Task<HttpClient> CreateClientAsync(TenantUser user, string[] projects, bool interactive)
        {
            var tokens = services.GetRequiredService<ITenantSecurityService>();
            var token = await tokens.CreateTokenAsync(new(owner.TenantId, owner.Id, $"Synthetic coverage {Guid.NewGuid():N}",
                Scopes: capabilities, AllowedProjectIds: projects), default);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
            if (interactive)
            {
                client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-TenantId", user.TenantId.ToString("D"));
                client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-UserId", user.Id.ToString("D"));
            }
            return client;
        }

        Task<ProjectHierarchy[]> ReadEdgesAsync()
            => db.ProjectHierarchies.AsNoTracking()
                .Where(row => row.ChildProjectId == child || row.ChildProjectId == leaf).ToArrayAsync();

        Task<Guid[]> ReadAuditAsync()
            => db.AuthorityOutboxEvents.AsNoTracking().Where(row => fixtureProjects.Contains(row.ProjectId))
                .Select(row => row.Id).ToArrayAsync();
    }
}
