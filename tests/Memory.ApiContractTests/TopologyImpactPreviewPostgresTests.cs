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
    public async Task Hosted_current_rights_binds_account_and_slash_project_to_read_only_authority()
    {
        var factory = environment.GetFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var suffix = Guid.NewGuid().ToString("N");
        var project = $"rights-fixture/{suffix}";
        var otherProject = $"rights-unavailable/{suffix}";
        var peer = new TenantUser
        {
            TenantId = owner.TenantId,
            Username = $"rights-peer-{suffix}",
            DisplayName = "Synthetic effective rights peer",
            Role = TenantUserRole.Member
        };
        db.TenantUsers.Add(peer);
        await db.SaveChangesAsync();

        var actors = services.GetRequiredService<IRequestActorAccessor>();
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        actors.Current = Writer(owner);
        await foundation.UpsertExplicitGrantAsync(
            new(null, project, owner.Id.ToString("D"), "read", AuthorizationEffect.Allow, "owner project grant", 0), default);
        await foundation.UpsertExplicitGrantAsync(
            new(null, project, peer.Id.ToString("D"), "download", AuthorizationEffect.Allow, "other principal grant", 0), default);
        await foundation.UpsertExplicitGrantAsync(
            new(null, project, owner.Id.ToString("D"), "export", AuthorizationEffect.Deny, "owner project denial", 0), default);
        await foundation.UpsertExplicitGrantAsync(
            new(null, project, owner.Id.ToString("D"), "download", AuthorizationEffect.Allow, "resource-only grant", 0, "File", "synthetic"), default);
        actors.Current = Writer(peer);
        await foundation.UpsertPolicyAsync(
            new(null, project, peer.Id.ToString("D"), "read", AuthorizationEffect.Deny, "peer policy denial", 0), default);

        var before = await ReadAuthorityAsync();
        using var caller = await ClientAsync(owner, [SecurityScopes.MemoryRead], [project]);
        using var peerClient = await ClientAsync(peer, [SecurityScopes.MemoryRead], [project]);
        using var writeOnly = await ClientAsync(owner, [SecurityScopes.MemoryWrite], [project]);
        var path = "/api/projects/hierarchy/effective-rights/current";
        var request = $"{path}?projectId={Uri.EscapeDataString(project.ToUpperInvariant())}&rights=read,download,export";

        var ownerResult = await ReadAsync(caller);
        ownerResult.PrincipalId.Should().Be(owner.Id.ToString("D"));
        ownerResult.Decisions.Select(decision => (decision.Right, decision.Allowed, decision.Tier)).Should()
            .Equal(("download", false, "DefaultDeny"), ("export", false, "Project"), ("read", true, "Project"));
        ownerResult.Decisions.Single(decision => decision.Right == "export").Explanation.Should().Contain("Denied at Project tier");
        ownerResult.Revisions.Should().Be(new SecurityRevisionVector(0, 0, 4, 0));

        var peerResult = await ReadAsync(peerClient);
        peerResult.PrincipalId.Should().Be(peer.Id.ToString("D"));
        peerResult.Decisions.Select(decision => (decision.Right, decision.Allowed, decision.Tier)).Should()
            .Equal(("download", false, "DefaultDeny"), ("export", false, "DefaultDeny"), ("read", false, "Project"));
        peerResult.Revisions.Should().Be(new SecurityRevisionVector(0, 1, 0, 0));

        using var hidden = await caller.GetAsync($"{path}?projectId={Uri.EscapeDataString(otherProject)}&rights=read");
        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await hidden.Content.ReadAsStringAsync()).Should().BeEmpty();
        using var spoofed = await caller.GetAsync($"{request}&principalId={peer.Id:D}");
        spoofed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await spoofed.Content.ReadAsStringAsync()).Should().Contain("InvalidCurrentEffectiveRights").And.NotContain(peer.Id.ToString("D"));
        using var forbidden = await writeOnly.GetAsync(request);
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ReadAuthorityAsync()).Should().BeEquivalentTo(before);

        ContextHubRequestActor Writer(TenantUser user) =>
            new(user.TenantId, user.Id, user.Username, user.Role, [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [project], true);

        async Task<HttpClient> ClientAsync(TenantUser user, string[] scopes, string[] projects)
        {
            var token = await services.GetRequiredService<ITenantSecurityService>().CreateTokenAsync(
                new(user.TenantId, user.Id, "Synthetic direct project effective rights", Scopes: scopes, AllowedProjectIds: projects), default);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
            return client;
        }

        async Task<EffectiveRightsResult> ReadAsync(HttpClient client)
        {
            using var response = await client.GetAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var result = (await response.Content.ReadFromJsonAsync<EffectiveRightsResult>())!;
            ProjectContext.Matches(result.ProjectId, project).Should().BeTrue();
            return result;
        }

        async Task<object> ReadAuthorityAsync() => new
        {
            Rules = await db.ProjectAuthorizationPolicies.AsNoTracking().Where(row => row.ProjectId == project).ToArrayAsync(),
            Grants = await db.ProjectExplicitGrants.AsNoTracking().Where(row => row.ProjectId == project).ToArrayAsync(),
            Revisions = await db.ProjectSecurityRevisions.AsNoTracking().Where(row => row.ProjectId == project).ToArrayAsync(),
            Edges = await db.ProjectHierarchies.AsNoTracking().Where(row => row.ChildProjectId == project || row.ParentProjectId == project).ToArrayAsync()
        };
    }

    [DockerRequiredFact]
    public async Task Hosted_preview_and_current_rights_agree_for_case_insensitive_inherited_rules()
    {
        var factory = environment.GetFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var suffix = Guid.NewGuid().ToString("N");
        var parent = $"right-case-parent-{suffix}";
        var alternate = $"right-case-alternate-{suffix}";
        var child = $"right-case-child/{suffix}";
        const string dimension = "organization";
        string[] projects = [parent, alternate, child];
        string[] scopes = [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite];
        string[] rights = ["download", "résumé"];
        var principal = owner.Id.ToString("D").ToUpperInvariant();
        var peer = new TenantUser
        {
            TenantId = owner.TenantId,
            Username = $"right-case-peer-{suffix}",
            DisplayName = "Synthetic case comparison peer",
            Role = TenantUserRole.Member,
            Status = TenantUserStatus.Active
        };
        db.TenantUsers.Add(peer);
        await db.SaveChangesAsync();

        var actors = services.GetRequiredService<IRequestActorAccessor>();
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        actors.Current = new(owner.TenantId, owner.Id, owner.Username, owner.Role, scopes, projects, true);
        var targetEdge = await foundation.UpsertTopologyEdgeAsync(new(parent, child, dimension, true, 0), default);
        await foundation.UpsertTopologyEdgeAsync(new(alternate, child, dimension, true, 0), default);
        await foundation.UpsertPolicyAsync(
            new(null, parent, principal, "RÉSUMÉ", AuthorizationEffect.Allow, "synthetic-inherited-policy", 0), default);
        await foundation.UpsertPolicyAsync(
            new(null, alternate, "*", "DownLoad", AuthorizationEffect.Allow, "synthetic-alternate-policy", 0), default);
        await foundation.UpsertExplicitGrantAsync(
            new(null, parent, principal, "DOWNLOAD", AuthorizationEffect.Deny, "synthetic-inherited-denial", 0), default);

        actors.Current = new(peer.TenantId, peer.Id, peer.Username, peer.Role, scopes, projects, true);
        await foundation.UpsertPolicyAsync(
            new(null, parent, principal, "Résumé", AuthorizationEffect.Deny, "synthetic-peer-policy", 0), default);

        var before = await ReadAuthorityAsync();
        var tokens = services.GetRequiredService<ITenantSecurityService>();
        var token = await tokens.CreateTokenAsync(
            new(owner.TenantId, owner.Id, "Synthetic case-insensitive topology preview", Scopes: scopes, AllowedProjectIds: projects), default);
        using var caller = factory.CreateClient();
        caller.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);

        var currentUri = "/api/projects/hierarchy/effective-rights/current" +
            $"?projectId={Uri.EscapeDataString(child)}&rights={Uri.EscapeDataString(string.Join(',', rights))}";
        using var currentResponse = await caller.GetAsync(currentUri);
        currentResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        currentResponse.Headers.CacheControl!.NoStore.Should().BeTrue();
        var current = (await currentResponse.Content.ReadFromJsonAsync<EffectiveRightsResult>())!;
        current.PrincipalId.Should().Be(owner.Id.ToString("D"));
        current.Decisions.Select(decision => (decision.Right, decision.Allowed, decision.Tier)).Should()
            .Equal(("download", false, "Inherited"), ("résumé", true, "Inherited"));
        current.Decisions.SelectMany(decision => decision.Evidence).Should().NotContain("synthetic-peer-policy");

        using var previewResponse = await caller.PostAsJsonAsync(Route,
            new TopologyImpactPreviewRequest(parent, child, dimension, targetEdge.Revision, rights));
        previewResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        previewResponse.Headers.CacheControl!.NoStore.Should().BeTrue();
        var previewJson = await previewResponse.Content.ReadAsStringAsync();
        previewJson.Should().NotContain("synthetic-").And.NotContain(principal).And.NotContain(owner.Id.ToString("D"));
        var preview = JsonSerializer.Deserialize<TopologyImpactPreviewResult>(previewJson, JsonSerializerOptions.Web)!;
        preview.Revision.Should().Be(targetEdge.Revision);
        preview.Decisions.Select(decision => (decision.Right, decision.BeforeAllowed)).Should()
            .Equal(current.Decisions.Select(decision => (decision.Right, decision.Allowed)));
        preview.Decisions.Select(decision => (decision.Right, decision.AfterAllowed)).Should()
            .Equal(("download", true), ("résumé", false));

        (await ReadAuthorityAsync()).Should().BeEquivalentTo(before);

        async Task<object> ReadAuthorityAsync() => new
        {
            Edges = await db.ProjectHierarchies.AsNoTracking().Where(row => row.ChildProjectId == child).ToArrayAsync(),
            Revisions = await db.ProjectSecurityRevisions.AsNoTracking().Where(row => projects.Contains(row.ProjectId)).ToArrayAsync(),
            Policies = await db.ProjectAuthorizationPolicies.AsNoTracking().Where(row => projects.Contains(row.ProjectId)).ToArrayAsync(),
            Grants = await db.ProjectExplicitGrants.AsNoTracking().Where(row => projects.Contains(row.ProjectId)).ToArrayAsync(),
            Audit = await db.AuthorityOutboxEvents.AsNoTracking()
                .Where(row => projects.Contains(row.ProjectId) && row.Category == "Authorization")
                .Select(row => row.Id).ToArrayAsync()
        };
    }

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
        var excludedParent = $"a-excluded-{suffix}";
        var secondParent = $"z-visible-{suffix}";
        var peerParent = $"peer-parent-{suffix}";
        string[] projects = [request.ParentProjectId, request.ChildProjectId, secondParent, peerParent];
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
            new(owner.TenantId, owner.Id, owner.Username, owner.Role, bothScopes, [.. projects, excludedParent], true);
        var topology = scope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
        var edge = await topology.UpsertTopologyEdgeAsync(
            new(request.ParentProjectId, request.ChildProjectId, request.Dimension, true, 0), default);
        await topology.UpsertTopologyEdgeAsync(
            new(request.ParentProjectId, request.ChildProjectId, "discussion", false, 0), default);
        var second = await topology.UpsertTopologyEdgeAsync(new(secondParent, request.ChildProjectId, "Ops", true, 0), default);
        await topology.UpsertTopologyEdgeAsync(new(excludedParent, request.ChildProjectId, "organization", true, 0), default);
        await topology.UpsertPolicyAsync(
            new(null, request.ParentProjectId, "*", "download", AuthorizationEffect.Allow, "synthetic-private-evidence", 0), default);
        db.ProjectHierarchies.Add(new ProjectHierarchy
        {
            TenantId = peer.TenantId,
            OwnerUserId = peer.Id,
            ParentProjectId = peerParent,
            ChildProjectId = request.ChildProjectId,
            Dimension = request.Dimension,
            AuthorizationInheritable = true,
            Revision = 3,
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch
        });
        await db.SaveChangesAsync();

        var tokens = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        using var caller = await ClientAsync(owner.Id, bothScopes);
        using var readOnly = await ClientAsync(owner.Id, [SecurityScopes.MemoryRead]);
        using var writeOnly = await ClientAsync(owner.Id, [SecurityScopes.MemoryWrite]);
        using var otherOwner = await ClientAsync(peer.Id, bothScopes);
        using var childOnly = await ClientAsync(owner.Id, bothScopes, [request.ChildProjectId]);
        using var parentOnly = await ClientAsync(owner.Id, bothScopes, [request.ParentProjectId]);
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;

        await AssertStatusAsync(anonymous, HttpStatusCode.Unauthorized);
        await AssertStatusAsync(readOnly, HttpStatusCode.Forbidden);
        await AssertStatusAsync(writeOnly, HttpStatusCode.Forbidden);

        var firstPage = await ReadEdgesAsync(caller, 0);
        firstPage.HasMore.Should().BeTrue();
        firstPage.Items.Should().ContainSingle().Which.Should().Be(
            new TopologyEdgeRevisionResult(request.ParentProjectId, request.ChildProjectId, request.Dimension, edge.Revision));
        var secondPage = await ReadEdgesAsync(caller, 1);
        secondPage.HasMore.Should().BeFalse();
        secondPage.Items.Should().ContainSingle().Which.Should().Be(new TopologyEdgeRevisionResult(secondParent, request.ChildProjectId, "Ops", second.Revision));
        var childOnlyPage = await ReadEdgesAsync(childOnly, 0);
        childOnlyPage.Items.Should().BeEmpty();
        childOnlyPage.HasMore.Should().BeFalse();
        var peerPage = await ReadEdgesAsync(otherOwner, 0);
        peerPage.Items.Should().ContainSingle().Which.ParentProjectId.Should().Be(peerParent);
        peerPage.HasMore.Should().BeFalse();
        using var denied = await parentOnly.GetAsync(EdgesRoute(0));
        denied.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await denied.Content.ReadAsStringAsync()).Should().BeEmpty();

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
            row.ChildProjectId == request.ChildProjectId && row.ParentProjectId == request.ParentProjectId && row.Dimension == request.Dimension);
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
            using var edges = await client.GetAsync(EdgesRoute(0));
            response.StatusCode.Should().Be(expected);
            lookupResponse.StatusCode.Should().Be(expected);
            edges.StatusCode.Should().Be(expected);
        }

        async Task<TopologyPreviewEdgesPage> ReadEdgesAsync(HttpClient client, int offset)
        {
            using var response = await client.GetAsync(EdgesRoute(offset));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var page = (await response.Content.ReadFromJsonAsync<TopologyPreviewEdgesPage>())!;
            page.ChildProjectId.Should().Be(request.ChildProjectId.ToUpperInvariant());
            page.Offset.Should().Be(offset);
            page.Limit.Should().Be(1);
            return page;
        }

        string EdgesRoute(int offset)
            => $"{Route}/edges?childProjectId={Uri.EscapeDataString(request.ChildProjectId.ToUpperInvariant())}&limit=1&offset={offset}";

        string EdgeRoute(string dimension)
            => $"{Route}/edge?parentProjectId={Uri.EscapeDataString(request.ParentProjectId.ToUpperInvariant())}" +
                $"&childProjectId={Uri.EscapeDataString(request.ChildProjectId)}&dimension={Uri.EscapeDataString(dimension)}";
    }
}
