using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class GraphAccountTests
{
    private static readonly Guid FirstNode = Guid.NewGuid();
    private static readonly Guid SecondNode = Guid.NewGuid();

    [Fact]
    public async Task Graph_discovery_and_details_use_the_circuit_account_without_ambient_http_context()
    {
        var account = new SkillCanonicalTagPanelTests.TagAuthenticationState().Account;
        var transport = new GraphTransport(Respond);
        using var http = CreateClient(transport);
        var api = new ContextHubApiClient(http);
        var request = new MemoryGraphRequest(ProjectId: "Project/Child");

        var graph = await api.GetMemoryGraphAsync(request, account, CancellationToken.None);
        var projects = await api.GetMemoryProjectsAsync("needle", 20, account, CancellationToken.None);
        var details = await api.GetMemoryDetailsAsync(FirstNode, account, CancellationToken.None);
        var absent = await api.GetMemoryDetailsAsync(Guid.Empty, account, CancellationToken.None);

        graph.Nodes.Should().HaveCount(2);
        projects.Should().ContainSingle().Which.ProjectId.Should().Be("fixture-project");
        details!.Document.Id.Should().Be(FirstNode);
        absent.Should().BeNull();
        transport.Requests.Should().HaveCount(4).And.OnlyContain(
            call => call.Tenant == account.TenantId.ToString("D") && call.User == account.UserId.ToString("D"));
        transport.Requests.Select(call => call.Uri.AbsolutePath).Should().Equal(
            "/api/memories/graph", "/api/memories/projects", $"/api/memories/{FirstNode:D}/details",
            $"/api/memories/{Guid.Empty:D}/details");
        transport.Requests[0].Uri.Query.Should().Contain("projectId=Project%2FChild");
        transport.Requests[1].Uri.Query.Should().Contain("query=needle").And.Contain("limit=20");

        static Task<HttpResponseMessage> Respond(Uri uri, string? user)
            => Task.FromResult(uri.AbsolutePath.EndsWith($"/{Guid.Empty:D}/details", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Reply(uri, "fixture"));
    }

    [Theory]
    [InlineData("projects")]
    [InlineData("graph")]
    [InlineData("details")]
    public async Task Graph_does_not_apply_inflight_results_from_a_previous_account(string delayedRoute)
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var previous = authentication.Account.UserId.ToString("D");
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Uri? heldUri = null;
        var transport = new GraphTransport((uri, user) =>
        {
            if (user != previous) return Task.FromResult(Reply(uri, "current"));
            if (!uri.AbsolutePath.EndsWith($"/{delayedRoute}", StringComparison.Ordinal))
                return Task.FromResult(Reply(uri, "previous"));

            heldUri = uri;
            begun.TrySetResult();
            return pending.Task;
        });
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());

        var first = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<Graph>(ParameterView.Empty));
        await begun.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.Dispatcher.InvokeAsync(() => authentication.ChangeAccount());
        pending.SetResult(Reply(heldUri!, "previous"));
        await first.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(5));
        var oldHtml = await renderer.Dispatcher.InvokeAsync(first.ToHtmlString);
        oldHtml.Should().NotContain("previous-private").And.NotContain("previous-project");

        var next = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<Graph>(ParameterView.Empty));
        var html = await renderer.Dispatcher.InvokeAsync(next.ToHtmlString);
        html.Should().Contain("current-private").And.Contain("current-project");
        transport.Requests.Where(call => call.User != previous).Should().HaveCount(3)
            .And.OnlyContain(call => call.User == authentication.Account.UserId.ToString("D"));
        var expectedPreviousCalls = delayedRoute == "projects" ? 1 : delayedRoute == "graph" ? 2 : 3;
        transport.Requests.Where(call => call.User == previous).Should().HaveCount(expectedPreviousCalls);
    }

    [Fact]
    public async Task Older_details_do_not_replace_a_newer_selection_in_the_same_account()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        bool holdFirst = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new GraphTransport((uri, user) =>
        {
            if (holdFirst && uri.AbsolutePath.EndsWith($"/{FirstNode:D}/details", StringComparison.Ordinal))
            {
                started.TrySetResult();
                return pending.Task;
            }

            return Task.FromResult(Reply(uri, "fixture"));
        });
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<Graph>(ParameterView.Empty));
        var graph = services.GetRequiredService<CaptureGraphActivator>().Current!;
        var select = typeof(Graph).GetMethod("SelectNodeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var field = typeof(Graph).GetField("_selectedDetails", BindingFlags.Instance | BindingFlags.NonPublic)!;

        holdFirst = true;
        var first = renderer.Dispatcher.InvokeAsync(() => (Task)select.Invoke(graph, [FirstNode])!);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.Dispatcher.InvokeAsync(() => (Task)select.Invoke(graph, [SecondNode])!);
        pending.SetResult(Json(Details(FirstNode, "older")));
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        var selected = (MemoryDetailsResult?)field.GetValue(graph);
        selected!.Document.Id.Should().Be(SecondNode);
        selected.Document.Content.Should().Be("fixture-private detail");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_graph_submission_keeps_its_draft_and_does_not_cross_an_account_change(bool changeAccount)
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var transport = new GraphTransport((uri, _) => Task.FromResult(Reply(uri, "fixture")));
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<Graph>(ParameterView.Empty));
        var graph = services.GetRequiredService<CaptureGraphActivator>().Current!;
        var load = typeof(Graph).GetMethod("LoadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tag = typeof(Graph).GetField("_tag", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var gate = (SemaphoreSlim)typeof(Graph).GetField("_refreshGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(graph)!;
        Task submitted = Task.CompletedTask;

        Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(5)));
        try
        {
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                tag.SetValue(graph, "submitted-tag");
                submitted = (Task)load.Invoke(graph, null)!;
                tag.SetValue(graph, "unsubmitted-tag");
            });
            if (changeAccount)
            {
                await renderer.Dispatcher.InvokeAsync(() => authentication.ChangeAccount(notify: false));
                await ApplyAuthenticationChangeAsync(renderer, graph, authentication.GetAuthenticationStateAsync());
            }
        }
        finally
        {
            gate.Release();
        }

        await submitted.WaitAsync(TimeSpan.FromSeconds(5));
        var graphCalls = transport.Requests.Where(call => call.Uri.AbsolutePath.EndsWith("/graph", StringComparison.Ordinal)).ToArray();
        if (changeAccount)
        {
            graphCalls.Should().ContainSingle();
            tag.GetValue(graph).Should().BeNull();
        }
        else
        {
            graphCalls.Should().HaveCount(2);
            graphCalls[^1].Uri.Query.Should().Contain("tag=submitted-tag");
            tag.GetValue(graph).Should().Be("unsubmitted-tag");
        }
    }

    [Fact]
    public async Task Pending_revalidation_for_the_same_account_preserves_graph_and_focus()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var transport = new GraphTransport((uri, user) => Task.FromResult(Reply(uri, "fixture")));
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var rendered = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<Graph>(ParameterView.Empty));
        var graph = services.GetRequiredService<CaptureGraphActivator>().Current!;
        var focus = typeof(Graph).GetMethod("ToggleFocusNodeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await renderer.Dispatcher.InvokeAsync(() => (Task)focus.Invoke(graph, null)!);

        var pending = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applying = ApplyAuthenticationChangeAsync(renderer, graph, pending.Task);
        (await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString)).Should().Contain("fixture-private");
        pending.SetResult(await authentication.GetAuthenticationStateAsync());
        await applying.WaitAsync(TimeSpan.FromSeconds(5));

        (await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString)).Should().Contain("fixture-private");
        var focused = typeof(Graph).GetField("_focusNodeId", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((Guid?)focused.GetValue(graph)).Should().Be(FirstNode);
        transport.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task An_older_authentication_notification_cannot_clear_a_new_accounts_graph()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var previous = authentication.Account.UserId.ToString("D");
        var transport = new GraphTransport((uri, user) =>
            Task.FromResult(Reply(uri, user == previous ? "previous" : "current")));
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var rendered = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<Graph>(ParameterView.Empty));
        var graph = services.GetRequiredService<CaptureGraphActivator>().Current!;

        var pending = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applying = ApplyAuthenticationChangeAsync(renderer, graph, pending.Task);
        var limit = typeof(Graph).GetField("_maxNodes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tag = typeof(Graph).GetField("_tag", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            limit.SetValue(graph, 119);
            tag.SetValue(graph, "previous-account-tag");
            authentication.ChangeAccount(notify: false);
        });
        var load = typeof(Graph).GetMethod("LoadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await renderer.Dispatcher.InvokeAsync(() => (Task)load.Invoke(graph, null)!);

        // Complete the older notification with a third identity after the new account has loaded.
        pending.SetResult(await new SkillCanonicalTagPanelTests.TagAuthenticationState().GetAuthenticationStateAsync());
        await applying.WaitAsync(TimeSpan.FromSeconds(5));
        var html = await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString);
        html.Should().Contain("current-private").And.NotContain("previous-private");
        var currentRequest = transport.Requests.Single(call => call.User == authentication.Account.UserId.ToString("D") &&
            call.Uri.AbsolutePath.EndsWith("/graph", StringComparison.Ordinal)).Uri;
        currentRequest.Query.Should().Contain("maxNodes=72").And.NotContain("previous-account-tag");
    }

    [Fact]
    public async Task Failed_refresh_rechecks_the_account_even_without_a_notification()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdRefresh = false;
        var transport = new GraphTransport((uri, _) =>
        {
            if (holdRefresh && uri.AbsolutePath.EndsWith("/graph", StringComparison.Ordinal))
            {
                started.TrySetResult();
                return pending.Task;
            }

            return Task.FromResult(Reply(uri, "previous"));
        });
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var rendered = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<Graph>(ParameterView.Empty));
        var graph = services.GetRequiredService<CaptureGraphActivator>().Current!;
        var load = typeof(Graph).GetMethod("LoadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        (await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString)).Should().Contain("previous-private");

        holdRefresh = true;
        var refreshing = renderer.Dispatcher.InvokeAsync(() => (Task)load.Invoke(graph, null)!);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.Dispatcher.InvokeAsync(() => authentication.ChangeAccount(notify: false));
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await refreshing.WaitAsync(TimeSpan.FromSeconds(5));

        (await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString)).Should().NotContain("previous-private");
    }

    private static Task ApplyAuthenticationChangeAsync(HtmlRenderer renderer, Graph graph, Task<AuthenticationState> state)
    {
        var apply = typeof(Graph).GetMethod("ApplyAuthenticationChangeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return renderer.Dispatcher.InvokeAsync(() => (Task)apply.Invoke(graph, [state])!);
    }

    [Fact]
    public async Task The_named_legacy_owner_can_still_read_all_three_graph_resources()
    {
        var authentication = new LegacyOwnerAuthentication();
        var transport = new GraphTransport((uri, user) => Task.FromResult(Reply(uri, "legacy")));
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var graph = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<Graph>(ParameterView.Empty));

        (await renderer.Dispatcher.InvokeAsync(graph.ToHtmlString)).Should().Contain("legacy-private");
        transport.Requests.Should().HaveCount(3).And.OnlyContain(call => call.Tenant == null && call.User == null);
    }

    private static ServiceProvider CreateServices(HttpClient http, AuthenticationStateProvider authentication)
        => new ServiceCollection()
            .AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<NavigationManager, GraphNavigationManager>()
            .AddSingleton(authentication)
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .AddSingleton<CaptureGraphActivator>()
            .AddSingleton<IComponentActivator>(provider => provider.GetRequiredService<CaptureGraphActivator>())
            .BuildServiceProvider();

    private static HttpClient CreateClient(HttpMessageHandler transport)
        => new(new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport })
        {
            BaseAddress = new Uri("https://contexthub.example.test")
        };

    private static HttpResponseMessage Reply(Uri uri, string label)
    {
        if (uri.AbsolutePath.EndsWith("/projects", StringComparison.Ordinal))
            return Json(new[] { new ProjectSuggestionResult($"{label}-project", 2) });
        if (uri.AbsolutePath.EndsWith("/graph", StringComparison.Ordinal))
            return Json(new MemoryGraphResult(
                [Node(FirstNode, $"{label}-private first"), Node(SecondNode, $"{label}-private second")],
                [new(FirstNode, SecondNode, "explicit", "reference")], new(1, 2, 1, false)));

        var id = uri.AbsolutePath.EndsWith($"/{SecondNode:D}/details", StringComparison.Ordinal) ? SecondNode : FirstNode;
        return Json(Details(id, label));
    }

    private static MemoryGraphNodeResult Node(Guid id, string title)
        => new(id, title, string.Empty, "project", MemoryType.Summary, MemoryScope.Project, MemoryStatus.Active, [],
            "fixture", string.Empty, DateTimeOffset.UtcNow, 1, 1, false, null, null, "fixture", 1, 0);

    private static MemoryDetailsResult Details(Guid id, string label)
        => new(new(id, string.Empty, MemoryScope.Project, MemoryType.Summary, "detail", $"{label}-private detail",
            string.Empty, "fixture", string.Empty, [], 1, 1, 1, MemoryStatus.Active, "{}", DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, "project"), [], []);

    private static HttpResponseMessage Json<T>(T value)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class GraphTransport(Func<Uri, string?, Task<HttpResponseMessage>> read) : HttpMessageHandler
    {
        public List<(Uri Uri, string? Tenant, string? User)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var tenant = request.Headers.TryGetValues("X-ContextHub-Act-As-TenantId", out var tenants) ? tenants.Single() : null;
            var user = request.Headers.TryGetValues("X-ContextHub-Act-As-UserId", out var users) ? users.Single() : null;
            Requests.Add((uri, tenant, user));
            return read(uri, user);
        }
    }

    private sealed class CaptureGraphActivator(IServiceProvider provider) : IComponentActivator
    {
        public Graph? Current { get; private set; }

        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)ActivatorUtilities.CreateInstance(provider, componentType);
            if (component is Graph graph) Current = graph;
            return component;
        }
    }

    private sealed class GraphNavigationManager : NavigationManager
    {
        public GraphNavigationManager() => Initialize("https://contexthub.example.test/", "https://contexthub.example.test/graph");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by the graph fixture.");
    }

    private sealed class LegacyOwnerAuthentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.Name, "LegacyOwner"), new(ClaimTypes.Role, TenantUserRole.Owner.ToString())], "Cookies"))));
    }
}
