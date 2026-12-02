using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class TopologyImpactPreviewPanelTests
{
    private static readonly TopologyEdgeRevisionResult Edge = new("Parent", "Project/Child", "organization", 7);
    private static readonly TopologyImpactPreviewRequest Request =
        new(Edge.ParentProjectId, Edge.ChildProjectId, Edge.Dimension, Edge.Revision, ["read"]);
    private static readonly TopologyImpactPreviewResult Preview =
        new(Edge.ParentProjectId, Edge.ChildProjectId, Edge.Dimension, Edge.Revision, [new("read", true, false)]);

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Preview_uses_the_selected_exact_edge_and_requires_a_new_read_after_it_is_stale_or_unavailable(HttpStatusCode status)
    {
        var queries = new List<TopologyPreviewEdgesQuery>();
        var previews = new List<TopologyImpactPreviewRequest>();
        await using var fixture = new Fixture(
            (query, _) =>
            {
                queries.Add(query);
                return Task.FromResult<TopologyPreviewEdgesPage?>(new(query.ChildProjectId, [Edge], 25, query.Offset, false));
            },
            (request, _) =>
            {
                previews.Add(request);
                return previews.Count == 1 ? Task.FromResult(Preview)
                    : Task.FromException<TopologyImpactPreviewResult>(new HttpRequestException("Synthetic stale or unavailable edge", null, status));
            });
        await fixture.MountAsync();
        queries.Should().BeEmpty();
        await fixture.ClickAsync("讀取可繼承關係");
        queries.Should().ContainSingle().Which.Should().Be(new TopologyPreviewEdgesQuery("Project/Child", 25, 0));
        await fixture.SelectEdgeAsync();
        await fixture.ClickAsync("預覽停用影響");
        previews.Should().ContainSingle().Which.Should().BeEquivalentTo(Request);
        fixture.Renderer.Elements().Single(element => element.Tag == "dd").Text.Trim()
            .Should().MatchRegex(@"^目前：\s*允許\s*，停用後：\s*拒絕$");

        await fixture.ClickAsync("預覽停用影響");
        previews.Should().HaveCount(2);
        queries.Should().ContainSingle();
        fixture.Contains("請重新讀取並選擇").Should().BeTrue();
        fixture.Renderer.Elements().Should().NotContain(element => element.Tag == "dd");
        fixture.Contains("預覽停用影響").Should().BeFalse();
    }

    [Fact]
    public async Task Delayed_edge_inventory_does_not_render_after_the_account_changes()
    {
        var requested = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<TopologyPreviewEdgesPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture(
            (_, token) =>
            {
                requested.SetResult(token);
                return response.Task;
            },
            (_, _) => throw new InvalidOperationException("An inventory read cannot send a preview."));
        await fixture.MountAsync();
        var load = fixture.ClickAsync("讀取可繼承關係");
        var token = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount());
        token.IsCancellationRequested.Should().BeTrue();
        response.SetResult(new("Project/Child", [Edge], 25, 0, false));
        await load;

        fixture.Contains("登入身分已變更").Should().BeTrue();
        fixture.Contains("Parent").Should().BeFalse();
        fixture.Contains("預覽停用影響").Should().BeFalse();
    }

    [Fact]
    public async Task Client_encodes_the_child_and_binds_both_requests_to_the_signed_in_account()
    {
        var account = new SkillCanonicalTagPanelTests.TagAuthenticationState().Account;
        using var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var client = new ContextHubApiClient(http);

        var page = await client.GetTopologyPreviewEdgesAsync(new("Project/Child", 25, 25), account, default);
        page!.Offset.Should().Be(25);
        handler.LastAccount.Should().Be(account);
        handler.LastUri!.AbsolutePath.Should().Be("/api/projects/hierarchy/impact-preview/edges");
        handler.LastUri.Query.Should().Contain("childProjectId=Project%2FChild").And.Contain("offset=25").And.Contain("limit=25");
        var preview = await client.PreviewTopologyImpactAsync(Request, account, default);
        handler.LastAccount.Should().Be(account);
        handler.LastUri!.AbsolutePath.Should().Be("/api/projects/hierarchy/impact-preview");
        handler.Received.Should().BeEquivalentTo(Request);
        preview.Should().BeEquivalentTo(Preview);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public WorkItemEditorTestRenderer Renderer { get; }
        public SkillCanonicalTagPanelTests.TagAuthenticationState Authentication { get; } = new();

        public Fixture(Func<TopologyPreviewEdgesQuery, CancellationToken, Task<TopologyPreviewEdgesPage?>> read,
            Func<TopologyImpactPreviewRequest, CancellationToken, Task<TopologyImpactPreviewResult>> preview)
        {
            var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            var owningAccount = Authentication.Account;
            ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) =>
            {
                args[1].Should().Be(owningAccount);
                return method switch
                {
                    nameof(IContextHubApiClient.GetTopologyPreviewEdgesAsync) => read((TopologyPreviewEdgesQuery)args[0]!, (CancellationToken)args[2]!),
                    nameof(IContextHubApiClient.PreviewTopologyImpactAsync) => preview((TopologyImpactPreviewRequest)args[0]!, (CancellationToken)args[2]!),
                    _ => throw new InvalidOperationException(method)
                };
            };
            _services = new ServiceCollection().AddLogging().AddSingleton(api)
                .AddSingleton<AuthenticationStateProvider>(Authentication).BuildServiceProvider();
            Renderer = new WorkItemEditorTestRenderer(_services, _services.GetRequiredService<ILoggerFactory>());
        }

        public Task MountAsync() => Renderer.MountAsync<TopologyImpactPreviewPanel>(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(TopologyImpactPreviewPanel.ChildProjectId)] = "Project/Child" }));

        public Task ClickAsync(string label) => Renderer.DispatchAsync(Renderer.Elements().Single(element =>
            element.Tag == "button" && element.Text.Trim() == label), "onclick", new MouseEventArgs());

        public Task SelectEdgeAsync() => Renderer.DispatchAsync(Renderer.Elements().Single(element => element.Tag == "select"),
            "onchange", new ChangeEventArgs { Value = "0" });

        public bool Contains(string text) => Renderer.Elements().Any(element => element.Text.Contains(text, StringComparison.Ordinal));

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeRendererAsync();
            _services.Dispose();
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public DashboardExportAccount? LastAccount { get; private set; }
        public Uri? LastUri { get; private set; }
        public TopologyImpactPreviewRequest? Received { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            LastAccount = account;
            if (request.Method == HttpMethod.Get)
            {
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new TopologyPreviewEdgesPage("Project/Child", [Edge], 25, 25, false))
                };
            }

            Received = await request.Content!.ReadFromJsonAsync<TopologyImpactPreviewRequest>(cancellationToken);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(Preview) };
        }
    }
}
