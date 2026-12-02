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
    private const string ScopedEdge = EdgePath + "?parentProjectId=Parent&childProjectId=Child&dimension=organization";
    private const string PrivateDetail = "private-version-or-topology-detail";
    private static readonly TopologyImpactPreviewRequest Request = new("Parent", "Child", "organization", 7, ["read", "download"]);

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

    private static async Task<WebApplication> HostAsync(PreviewStore store, bool read = true, bool write = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IPlatformFoundationStore>(store);
        builder.Services.AddSingleton<IRequestActorAccessor>(new FixtureActor(read, write));
        builder.Services.AddAuthentication("synthetic").AddScheme<AuthenticationSchemeOptions, FixtureAuth>("synthetic", _ => { });
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.Use(CloudflareCacheHeaders.ApplyNoStorePolicyAsync);
        app.UseAuthentication();
        app.UseAuthorization();
        var hierarchy = app.MapGroup("/api/projects/hierarchy");
        hierarchy.RequireAuthIfEnabled(true);
        hierarchy.MapTopologyImpactPreviewEndpoints(true);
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
            [Request.ParentProjectId, Request.ChildProjectId], true);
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
            => throw new NotSupportedException();
        public Task<CanonicalTagSuggestion> SuggestTagAsync(CanonicalTagSuggestionRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
