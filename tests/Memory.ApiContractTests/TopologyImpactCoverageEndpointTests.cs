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
        var target = await store.UpsertTopologyEdgeAsync(new(parent, child, "organization", true, 0), default);
        await store.UpsertTopologyEdgeAsync(new(child, leaf, "repository", true, 0), default);
        await store.UpsertPolicyAsync(new(null, parent, "*", "download", AuthorizationEffect.Allow, "fixture-owner-rule", 0), default);

        actors.Current = new(peer.TenantId, peer.Id, peer.Username, peer.Role, capabilities, [], IsAuthenticated: true);
        await store.UpsertTopologyEdgeAsync(new(parent, child, "organization", true, 0), default);
        var expectedEdges = await ReadEdgesAsync();
        var expectedAudit = await ReadAuditAsync();
        var request = new TopologyImpactCoverageRequest(parent, child, "organization", target.Revision);

        using var dashboard = await CreateClientAsync(owner, allProjects, interactive: true);
        using var response = await dashboard.PostAsJsonAsync(Route, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(["revision", "owner", "tenant"]);
        var result = json.RootElement.Deserialize<TopologyImpactCoverageResult>(JsonSerializerOptions.Web);
        result!.Revision.Should().Be(target.Revision);
        result.Owner.Should().Be(new TopologyImpactCoverageScope(2, 2, 0, 2));
        result.Tenant.Should().Be(new TopologyImpactCoverageScope(2, 2, 0, 0));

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
