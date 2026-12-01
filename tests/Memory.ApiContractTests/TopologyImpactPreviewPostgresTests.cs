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

public sealed class TopologyImpactPreviewPostgresTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    private const string Route = "/api/projects/hierarchy/impact-preview";

    [DockerRequiredFact]
    public async Task Hosted_preview_honors_both_token_scopes_exact_revision_and_owner_isolation()
    {
        var factory = environment.GetFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var suffix = Guid.NewGuid().ToString("N");
        var request = new TopologyImpactPreviewRequest(
            $"preview-parent-{suffix}", $"preview-child-{suffix}", "organization", 1, ["download"]);
        string[] projects = [request.ParentProjectId, request.ChildProjectId];
        string[] bothScopes = [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite];
        var peer = new TenantUser
        {
            TenantId = owner.TenantId,
            Username = $"preview-peer-{suffix}",
            DisplayName = "Synthetic preview peer",
            Role = TenantUserRole.Member,
            Status = TenantUserStatus.Active
        };
        db.TenantUsers.Add(peer);
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current =
            new(owner.TenantId, owner.Id, owner.Username, owner.Role, bothScopes, projects, true);
        var topology = scope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
        var edge = await topology.UpsertTopologyEdgeAsync(
            new(request.ParentProjectId, request.ChildProjectId, request.Dimension, true, 0), default);
        await topology.UpsertTopologyEdgeAsync(
            new(request.ParentProjectId, request.ChildProjectId, "discussion", false, 0), default);
        await topology.UpsertPolicyAsync(
            new(null, request.ParentProjectId, "*", "download", AuthorizationEffect.Allow, "synthetic-private-evidence", 0), default);

        var tokens = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        using var caller = await ClientAsync(owner.Id, bothScopes);
        using var readOnly = await ClientAsync(owner.Id, [SecurityScopes.MemoryRead]);
        using var writeOnly = await ClientAsync(owner.Id, [SecurityScopes.MemoryWrite]);
        using var otherOwner = await ClientAsync(peer.Id, bothScopes);
        using var childOnly = await ClientAsync(owner.Id, bothScopes, [request.ChildProjectId]);
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;

        await AssertStatusAsync(anonymous, HttpStatusCode.Unauthorized);
        await AssertStatusAsync(readOnly, HttpStatusCode.Forbidden);
        await AssertStatusAsync(writeOnly, HttpStatusCode.Forbidden);

        using var lookup = await caller.GetAsync(EdgeRoute(request.Dimension));
        lookup.StatusCode.Should().Be(HttpStatusCode.OK);
        lookup.Headers.CacheControl!.NoStore.Should().BeTrue();
        var revision = await lookup.Content.ReadFromJsonAsync<TopologyEdgeRevisionResult>();
        revision.Should().BeEquivalentTo(new TopologyEdgeRevisionResult(request.ParentProjectId.ToUpperInvariant(),
            request.ChildProjectId, request.Dimension, edge.Revision));
        using var hiddenEdge = await otherOwner.GetAsync(EdgeRoute(request.Dimension));
        using var disallowedParent = await childOnly.GetAsync(EdgeRoute(request.Dimension));
        using var discussion = await caller.GetAsync(EdgeRoute("discussion"));
        foreach (var response in new[] { hiddenEdge, disallowedParent, discussion })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
        }

        var preview = new TopologyImpactPreviewRequest(revision!.ParentProjectId, revision.ChildProjectId,
            revision.Dimension, revision.Revision, request.Rights);
        using var allowed = await caller.PostAsJsonAsync(Route, preview);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        allowed.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await allowed.Content.ReadAsStringAsync();
        body.Should().NotContain("synthetic-private-evidence").And.NotContain(owner.Id.ToString("D"));
        var result = JsonSerializer.Deserialize<TopologyImpactPreviewResult>(body, JsonSerializerOptions.Web);
        result.Should().BeEquivalentTo(new TopologyImpactPreviewResult(preview.ParentProjectId, preview.ChildProjectId,
            preview.Dimension, edge.Revision, [new("download", true, false)]));

        var stale = request with { ExpectedRevision = edge.Revision + 1 };
        using var conflict = await caller.PostAsJsonAsync(Route, stale);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var conflictBody = await conflict.Content.ReadFromJsonAsync<JsonElement>();
        conflictBody.EnumerateObject().Select(property => property.Name).Should().Equal("code");
        conflictBody.GetProperty("code").GetString().Should().Be(SafeEditConflictCodes.StaleReadVersion);

        using var hidden = await otherOwner.PostAsJsonAsync(Route, request);
        using var hiddenStale = await otherOwner.PostAsJsonAsync(Route, stale);
        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        hiddenStale.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await hidden.Content.ReadAsStringAsync()).Should().BeEmpty();
        (await hiddenStale.Content.ReadAsStringAsync()).Should().BeEmpty();

        var persisted = await db.ProjectHierarchies.AsNoTracking().SingleAsync(row =>
            row.TenantId == owner.TenantId && row.OwnerUserId == owner.Id &&
            row.ChildProjectId == request.ChildProjectId && row.Dimension == request.Dimension);
        persisted.Revision.Should().Be(edge.Revision);
        persisted.AuthorizationInheritable.Should().BeTrue();

        async Task<HttpClient> ClientAsync(Guid userId, IReadOnlyList<string> scopes, IReadOnlyList<string>? allowedProjects = null)
        {
            var token = await tokens.CreateTokenAsync(new(owner.TenantId, userId, "Synthetic topology preview",
                Scopes: scopes, AllowedProjectIds: allowedProjects ?? projects), default);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
            return client;
        }

        async Task AssertStatusAsync(HttpClient client, HttpStatusCode expected)
        {
            using var response = await client.PostAsJsonAsync(Route, request);
            using var lookupResponse = await client.GetAsync(EdgeRoute(request.Dimension));
            response.StatusCode.Should().Be(expected);
            lookupResponse.StatusCode.Should().Be(expected);
        }

        string EdgeRoute(string dimension)
            => $"{Route}/edge?parentProjectId={Uri.EscapeDataString(request.ParentProjectId.ToUpperInvariant())}" +
                $"&childProjectId={Uri.EscapeDataString(request.ChildProjectId)}&dimension={Uri.EscapeDataString(dimension)}";
    }
}
