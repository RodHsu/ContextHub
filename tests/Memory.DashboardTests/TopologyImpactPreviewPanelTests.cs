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
using Microsoft.AspNetCore.WebUtilities;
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
    public async Task Current_rights_does_not_require_an_edge_and_keeps_raw_evidence_out_of_the_page()
    {
        var calls = 0;
        await using var fixture = new Fixture(
            (_, _) => throw new InvalidOperationException("Current rights must work without topology edges."),
            (_, _) => throw new InvalidOperationException("Current rights must not preview a mutation."),
            (project, rights, account, _) =>
            {
                calls++;
                project.Should().Be("Project/Child");
                rights.Should().Equal("read", "write");
                return Task.FromResult<EffectiveRightsResult?>(new(project, account.UserId.ToString("D"), new(31, 12, 9, 4),
                    [new("read", true, "Inherited", ["synthetic raw evidence"], "Read policy applies."),
                     new("write", false, "Project", ["synthetic raw evidence"], "An explicit denial applies.")]));
            });
        await fixture.MountAsync();
        calls.Should().Be(0);
        await fixture.EditRightsAsync("read, READ");
        await fixture.SubmitRightsAsync();
        calls.Should().Be(0);
        fixture.Contains("請輸入 1 至 8 個不同的明確權限").Should().BeTrue();

        await fixture.EditRightsAsync("read,write");
        await fixture.SubmitRightsAsync();
        calls.Should().Be(1);
        fixture.Contains("Read policy applies.").Should().BeTrue();
        fixture.Contains("An explicit denial applies.").Should().BeTrue();
        fixture.Contains("synthetic raw evidence").Should().BeFalse();
        await fixture.EditRightsAsync("read");
        fixture.Contains("Read policy applies.").Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Current_rights_does_not_render_a_different_principal_or_a_late_response_after_account_switch(bool switchAccount)
    {
        var started = new TaskCompletionSource<DashboardExportAccount>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<EffectiveRightsResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture(
            (_, _) => throw new InvalidOperationException("Unexpected inventory request."),
            (_, _) => throw new InvalidOperationException("Unexpected impact preview."),
            (_, _, account, _) =>
            {
                started.SetResult(account);
                return result.Task;
            });
        await fixture.MountAsync();
        var read = fixture.SubmitRightsAsync();
        var account = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (switchAccount) await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount());
        var user = switchAccount ? account.UserId : Guid.NewGuid();
        result.SetResult(new("Project/Child", user.ToString("D"), new(2, 3, 4, 5),
            [new("read", true, "Project", [], "A stale decision never appears.")]));
        await read;

        fixture.Contains("A stale decision never appears.").Should().BeFalse();
        fixture.Contains(switchAccount ? "登入身分已變更" : "目前無法讀取專案權限").Should().BeTrue();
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

        var effective = await client.GetCurrentProjectRightsAsync("Project/Child", ["read", "write"], account, default);
        handler.LastAccount.Should().Be(account);
        handler.LastUri!.AbsolutePath.Should().Be("/api/projects/hierarchy/effective-rights/current");
        handler.LastUri.Query.Should().Contain("projectId=Project%2FChild");
        var query = QueryHelpers.ParseQuery(handler.LastUri.Query);
        query.Keys.Should().BeEquivalentTo("projectId", "rights");
        query["rights"].ToString().Should().Be("read,write");
        effective!.PrincipalId.Should().Be(account.UserId.ToString("D"));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public WorkItemEditorTestRenderer Renderer { get; }
        public SkillCanonicalTagPanelTests.TagAuthenticationState Authentication { get; } = new();

        public Fixture(Func<TopologyPreviewEdgesQuery, CancellationToken, Task<TopologyPreviewEdgesPage?>> read,
            Func<TopologyImpactPreviewRequest, CancellationToken, Task<TopologyImpactPreviewResult>> preview,
            Func<string, IReadOnlyList<string>, DashboardExportAccount, CancellationToken, Task<EffectiveRightsResult?>>? current = null)
        {
            var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            var owningAccount = Authentication.Account;
            ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) =>
            {
                if (method == nameof(IContextHubApiClient.GetCurrentProjectRightsAsync))
                {
                    args[2].Should().Be(owningAccount);
                    return current!((string)args[0]!, (IReadOnlyList<string>)args[1]!,
                        (DashboardExportAccount)args[2]!, (CancellationToken)args[3]!);
                }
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

        public Task EditRightsAsync(string value) => Renderer.DispatchAsync(Renderer.Elements().Single(element => element.Tag == "input"),
            "oninput", new ChangeEventArgs { Value = value });

        public Task SubmitRightsAsync() => Renderer.DispatchAsync(Renderer.Elements().Single(element => element.Tag == "form"),
            "onsubmit", EventArgs.Empty);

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
            if (LastUri!.AbsolutePath.EndsWith("/effective-rights/current", StringComparison.Ordinal))
            {
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new EffectiveRightsResult("Project/Child", account!.UserId.ToString("D"), new(1, 1, 1, 1), []))
                };
            }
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
