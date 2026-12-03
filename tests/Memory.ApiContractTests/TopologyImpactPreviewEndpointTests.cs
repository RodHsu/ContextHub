using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.McpServer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.ApiContractTests;

public sealed class TopologyImpactPreviewEndpointTests
{
    private const string Path = "/api/projects/hierarchy/impact-preview";
    private const string EdgePath = Path + "/edge";
    private const string EdgesPath = Path + "/edges?childProjectId=Child";
    private const string CurrentRightsPath = "/api/projects/hierarchy/effective-rights/current";
    private const string CurrentRights = CurrentRightsPath + "?projectId=%20Team%2FProject%20&rights=read%2C%20download";
    private const string ScopedEdge = EdgePath + "?parentProjectId=Parent&childProjectId=Child&dimension=organization";
    private const string PrivateDetail = "private-version-or-topology-detail";
    private static readonly TopologyImpactPreviewRequest Request = new("Parent", "Child", "organization", 7, ["read", "download"]);

    [Fact]
    public async Task Current_rights_bind_slash_project_and_active_user_without_resource_overrides()
    {
        var store = new PreviewStore();
        var actor = new FixtureActor(true, false);
        await using var app = await HostAsync(store, actor: actor);
        using var caller = CreateClient(app);
        using var response = await caller.GetAsync(CurrentRights);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        store.Evaluation.Project.Should().Be("Team/Project");
        store.Evaluation.Principal.Should().Be(actor.Current.UserId!.Value.ToString("D"));
        store.Evaluation.Rights.Should().Equal("read", "download");
        store.Evaluation.ResourceType.Should().BeNull();
        store.Evaluation.ResourceId.Should().BeNull();
        var result = await response.Content.ReadFromJsonAsync<EffectiveRightsResult>();
        result!.Decisions.Select(decision => (decision.Right, decision.Allowed, decision.Tier)).Should()
            .Equal(("read", true, "Project"), ("download", false, "DefaultDeny"));

        using var hidden = await caller.GetAsync(CurrentRightsPath + "?projectId=Another%2FProject&rights=read");
        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await hidden.Content.ReadAsStringAsync()).Should().BeEmpty();
        store.Evaluations.Should().Be(1);

        foreach (var invalid in new[]
        {
            CurrentRights + "&projectId=Team%2FProject", CurrentRights + "&rights=read", CurrentRights + "&principalId=other",
            CurrentRights + "&resourceId=target", CurrentRightsPath + "?projectId=Team%2FProject",
            CurrentRightsPath + "?projectId=default&rights=read", CurrentRightsPath + "?projectId=SHARED&rights=read",
            CurrentRightsPath + "?projectId=user&rights=read", CurrentRightsPath + "?projectId=Team%2F%2A&rights=read",
            CurrentRightsPath + "?projectId=Team%2FProject&rights=read,READ", CurrentRightsPath + "?projectId=Team%2FProject&rights=read,",
            CurrentRightsPath + "?projectId=Team%2FProject&rights=a,b,c,d,e,f,g,h,i",
            CurrentRightsPath + "?projectId=Team%2FProject&rights=" + new string('x', 201)
        })
        {
            using var malformed = await caller.GetAsync(invalid);
            malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            malformed.Headers.CacheControl!.NoStore.Should().BeTrue();
            (await malformed.Content.ReadAsStringAsync()).Should().Contain("InvalidCurrentEffectiveRights").And.NotContain("decisions");
        }
        store.Evaluations.Should().Be(1);
    }

    [Fact]
    public async Task Current_rights_require_authenticated_tenant_user_and_memory_read()
    {
        var store = new PreviewStore();
        var actor = new FixtureActor(true, false);
        var valid = actor.Current;
        await using var app = await HostAsync(store, actor: actor);
        using var caller = CreateClient(app);
        using var anonymous = CreateClient(app, authenticated: false);
        using var challenge = await anonymous.GetAsync(CurrentRights);
        challenge.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        foreach (var missing in new[]
        {
            valid with { IsAuthenticated = false }, valid with { IsServiceActor = true }, valid with { Scopes = [] },
            valid with { UserId = null }, valid with { TenantId = null },
            valid with { UserId = Guid.Empty }, valid with { TenantId = Guid.Empty }
        })
        {
            actor.Current = missing;
            using var forbidden = await caller.GetAsync(CurrentRights);
            forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        store.Evaluations.Should().Be(0);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("other-project")]
    [InlineData("other-principal")]
    [InlineData("other-rights")]
    public async Task Current_rights_withhold_unavailable_or_mismatched_authority_response(string outcome)
    {
        var store = new PreviewStore { Outcome = outcome };
        await using var app = await HostAsync(store);
        using var client = CreateClient(app);
        using var response = await client.GetAsync(CurrentRights);
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should().Contain("CurrentEffectiveRightsUnavailable")
            .And.NotContain(PrivateDetail).And.NotContain("decisions");
    }

    [Fact]
    public async Task Exact_edge_revision_can_be_used_for_preview_without_exposing_other_topology()
    {
        var store = new PreviewStore();
        await using var app = await HostAsync(store);
        using var client = CreateClient(app);
        using var lookup = await client.GetAsync(ScopedEdge);

        lookup.StatusCode.Should().Be(HttpStatusCode.OK);
        lookup.Headers.CacheControl!.NoStore.Should().BeTrue();
        store.EdgeRequest.Should().BeEquivalentTo(new TopologyEdgeRevisionRequest("Parent", "Child", "organization"));
        using var json = JsonDocument.Parse(await lookup.Content.ReadAsStringAsync());
        json.RootElement.EnumerateObject().Select(property => property.Name).Should()
            .BeEquivalentTo(["parentProjectId", "childProjectId", "dimension", "revision"]);
        var edge = (await lookup.Content.ReadFromJsonAsync<TopologyEdgeRevisionResult>())!;
        using var preview = await client.PostAsJsonAsync(Path,
            new TopologyImpactPreviewRequest(edge.ParentProjectId, edge.ChildProjectId, edge.Dimension, edge.Revision, Request.Rights));

        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        store.Received.Should().BeEquivalentTo(Request);
    }

    [Fact]
    public async Task Edge_inventory_passes_one_child_and_returns_only_the_bounded_page_shape()
    {
        var store = new PreviewStore();
        await using var app = await HostAsync(store);
        using var client = CreateClient(app);
        using var duplicate = await client.GetAsync(EdgesPath + "&childProjectId=Other");
        duplicate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        duplicate.Headers.CacheControl!.NoStore.Should().BeTrue();
        store.EdgesQuery.Should().BeNull();

        using var response = await client.GetAsync(EdgesPath + "&limit=1&offset=3");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        store.EdgesQuery.Should().Be(new TopologyPreviewEdgesQuery("Child", 1, 3));
        var result = await response.Content.ReadFromJsonAsync<TopologyPreviewEdgesPage>();
        result.Should().BeEquivalentTo(new TopologyPreviewEdgesPage("Child", [new("Parent", "Child", "organization", 7)], 1, 3, false));
    }

    [Theory]
    [InlineData(EdgePath)]
    [InlineData(ScopedEdge + "&dimension=discussion")]
    public async Task Edge_lookup_requires_one_explicit_value_for_each_key(string path)
    {
        var store = new PreviewStore();
        await using var app = await HostAsync(store);
        using var client = CreateClient(app);
        using var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        store.EdgeRequest.Should().BeNull();
    }

    [Fact]
    public async Task Edge_lookup_keeps_missing_and_inaccessible_edges_indistinguishable()
    {
        var store = new PreviewStore { Outcome = "missing" };
        await using var app = await HostAsync(store);
        using var client = CreateClient(app);
        using var missing = await client.GetAsync(ScopedEdge);
        store.Outcome = "inaccessible";
        using var inaccessible = await client.GetAsync(ScopedEdge);

        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        inaccessible.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.Headers.CacheControl!.NoStore.Should().BeTrue();
        inaccessible.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await inaccessible.Content.ReadAsStringAsync()).Should().Be(await missing.Content.ReadAsStringAsync())
            .And.NotContain(PrivateDetail);
    }

    [Fact]
    public async Task Preview_binds_exact_request_and_exposes_only_the_caller_decisions()
    {
        var store = new PreviewStore();
        await using var app = await HostAsync(store);
        using var client = CreateClient(app);
        using var response = await client.PostAsJsonAsync(Path, Request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        store.Calls.Should().Be(1);
        store.Received.Should().BeEquivalentTo(Request);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.EnumerateObject().Select(property => property.Name).Should()
            .BeEquivalentTo(["parentProjectId", "childProjectId", "dimension", "revision", "decisions"]);
        var decisions = json.RootElement.GetProperty("decisions");
        decisions.GetArrayLength().Should().Be(2);
        decisions[0].EnumerateObject().Select(property => property.Name).Should()
            .BeEquivalentTo(["right", "beforeAllowed", "afterAllowed"]);
        decisions[0].GetProperty("right").GetString().Should().Be("read");
        decisions[0].GetProperty("beforeAllowed").GetBoolean().Should().BeTrue();
        decisions[0].GetProperty("afterAllowed").GetBoolean().Should().BeFalse();
    }

    [Theory]
    [InlineData(false, true, true, HttpStatusCode.Unauthorized)]
    [InlineData(true, false, true, HttpStatusCode.Forbidden)]
    [InlineData(true, true, false, HttpStatusCode.Forbidden)]
    public async Task Preview_requires_authentication_and_both_scopes_before_the_use_case(
        bool authenticated, bool read, bool write, HttpStatusCode expected)
    {
        var store = new PreviewStore();
        await using var app = await HostAsync(store, read, write);
        using var client = CreateClient(app, authenticated);
        using var response = await client.PostAsJsonAsync(Path, Request);
        using var lookup = await client.GetAsync(ScopedEdge);
        using var edges = await client.GetAsync(EdgesPath);

        response.StatusCode.Should().Be(expected);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        lookup.StatusCode.Should().Be(expected);
        lookup.Headers.CacheControl!.NoStore.Should().BeTrue();
        edges.StatusCode.Should().Be(expected);
        edges.Headers.CacheControl!.NoStore.Should().BeTrue();
        store.Calls.Should().Be(0);
        store.EdgeRequest.Should().BeNull();
        store.EdgesQuery.Should().BeNull();
    }

    [Fact]
    public async Task Missing_and_inaccessible_topology_return_the_same_opaque_result()
    {
        var store = new PreviewStore { Outcome = "missing" };
        await using var app = await HostAsync(store);
        using var client = CreateClient(app);
        using var missing = await client.PostAsJsonAsync(Path, Request);
        store.Outcome = "inaccessible";
        using var inaccessible = await client.PostAsJsonAsync(Path, Request);

        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        inaccessible.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var body = await missing.Content.ReadAsStringAsync();
        (await inaccessible.Content.ReadAsStringAsync()).Should().Be(body);
        body.Should().NotContain(PrivateDetail);
    }

    [Theory]
    [InlineData("invalid", HttpStatusCode.BadRequest, "InvalidTopologyPreview")]
    [InlineData("stale", HttpStatusCode.Conflict, SafeEditConflictCodes.StaleReadVersion)]
    [InlineData("unavailable", HttpStatusCode.ServiceUnavailable, "TopologyImpactPreviewUnavailable")]
    public async Task Preview_errors_have_stable_codes_and_keep_private_authority_out_of_the_payload(
        string outcome, HttpStatusCode expected, string code)
    {
        var store = new PreviewStore { Outcome = outcome };
        await using var app = await HostAsync(store);
        using var client = CreateClient(app);
        using var response = await client.PostAsJsonAsync(Path, Request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(expected);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        body.Should().NotContain(PrivateDetail).And.NotContain("currentVersion").And.NotContain("currentRevision")
            .And.NotContain("decisions").And.NotContain("193485");
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("code").GetString().Should().Be(code);
    }

    private static async Task<WebApplication> HostAsync(PreviewStore store, bool read = true, bool write = true, FixtureActor? actor = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IPlatformFoundationStore>(store);
        builder.Services.AddSingleton<IRequestActorAccessor>(actor ?? new FixtureActor(read, write));
        builder.Services.AddAuthentication("synthetic").AddScheme<AuthenticationSchemeOptions, FixtureAuth>("synthetic", _ => { });
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.Use(CloudflareCacheHeaders.ApplyNoStorePolicyAsync);
        app.UseAuthentication();
        app.UseAuthorization();
        var hierarchy = app.MapGroup("/api/projects/hierarchy");
        hierarchy.RequireAuthIfEnabled(true);
        hierarchy.MapTopologyImpactPreviewEndpoints(true);
        hierarchy.MapCurrentProjectEffectiveRightsEndpoint(true);
        await app.StartAsync();
        return app;
    }

    private static HttpClient CreateClient(WebApplication app, bool authenticated = true)
    {
        var client = app.GetTestClient();
        if (authenticated) client.DefaultRequestHeaders.Add("X-Test-Authentication", "synthetic");
        return client;
    }

    private sealed class FixtureActor(bool read, bool write) : IRequestActorAccessor
    {
        public ContextHubRequestActor Current { get; set; } = new(Guid.NewGuid(), Guid.NewGuid(), "synthetic", TenantUserRole.Member,
            (read ? new[] { SecurityScopes.MemoryRead } : []).Concat(write ? [SecurityScopes.MemoryWrite] : []).ToArray(),
            [Request.ParentProjectId, Request.ChildProjectId, "TEAM/PROJECT"], true);
    }

    private sealed class FixtureAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            => Task.FromResult(Request.Headers.ContainsKey("X-Test-Authentication")
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(Scheme.Name)), Scheme.Name))
                : AuthenticateResult.NoResult());
    }

    private sealed class PreviewStore : IPlatformFoundationStore
    {
        public string? Outcome { get; set; }
        public int Calls { get; private set; }
        public int Evaluations { get; private set; }
        public (string Project, string Principal, string[] Rights, string? ResourceType, string? ResourceId) Evaluation { get; private set; }
        public TopologyImpactPreviewRequest? Received { get; private set; }
        public TopologyEdgeRevisionRequest? EdgeRequest { get; private set; }
        public TopologyPreviewEdgesQuery? EdgesQuery { get; private set; }

        public Task<TopologyPreviewEdgesPage> ListTopologyPreviewEdgesAsync(TopologyPreviewEdgesQuery query, CancellationToken cancellationToken)
        {
            EdgesQuery = query;
            return Task.FromResult(new TopologyPreviewEdgesPage(query.ChildProjectId,
                [new("Parent", query.ChildProjectId, "organization", 7)], query.Limit, query.Offset, false));
        }

        public Task<TopologyEdgeRevisionResult?> ReadTopologyEdgeRevisionAsync(TopologyEdgeRevisionRequest request, CancellationToken cancellationToken)
        {
            EdgeRequest = request;
            return Outcome switch
            {
                "inaccessible" => throw new UnauthorizedAccessException(PrivateDetail),
                "missing" => Task.FromResult<TopologyEdgeRevisionResult?>(null),
                _ => Task.FromResult<TopologyEdgeRevisionResult?>(new(request.ParentProjectId, request.ChildProjectId, request.Dimension, 7))
            };
        }

        public Task<TopologyImpactPreviewResult?> PreviewDisablingEdgeAsync(TopologyImpactPreviewRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            Received = request;
            return Outcome switch
            {
                "inaccessible" => throw new UnauthorizedAccessException(PrivateDetail),
                "invalid" => throw new ArgumentException(PrivateDetail),
                "stale" => throw new SafeEditConflictException(SafeEditConflictCodes.StaleReadVersion, 193485),
                "unavailable" => throw new TopologyImpactPreviewUnavailableException(),
                "missing" => Task.FromResult<TopologyImpactPreviewResult?>(null),
                _ => Task.FromResult<TopologyImpactPreviewResult?>(new(request.ParentProjectId, request.ChildProjectId, request.Dimension,
                    request.ExpectedRevision, [new("read", true, false), new("download", false, false)]))
            };
        }

        public Task<AuthorizationTopologyEdge> UpsertTopologyEdgeAsync(TopologyEdgeUpsertRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<AuthorizationRule> UpsertPolicyAsync(AuthorizationRuleUpsertRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<AuthorizationRule> UpsertExplicitGrantAsync(AuthorizationRuleUpsertRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<EffectiveRightsResult> EvaluateAsync(string projectId, string principalId, IReadOnlyList<string> rights,
            string? resourceType, string? resourceId, CancellationToken cancellationToken)
        {
            Evaluations++;
            Evaluation = (projectId, principalId, rights.ToArray(), resourceType, resourceId);
            var result = new EffectiveRightsResult(projectId, principalId, new(0, 0, 1, 0),
                [new("read", true, "Project", [], "Allowed by fixture"), new("download", false, "DefaultDeny", [], "Denied by fixture")]);
            return Task.FromResult(Outcome switch
            {
                "unavailable" => throw new TimeoutException(PrivateDetail),
                "other-project" => result with { ProjectId = PrivateDetail },
                "other-principal" => result with { PrincipalId = PrivateDetail },
                "other-rights" => result with { Decisions = [result.Decisions[0], result.Decisions[0] with { Right = PrivateDetail }] },
                _ => result
            });
        }
        public Task<CanonicalTagSuggestion> SuggestTagAsync(CanonicalTagSuggestionRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
