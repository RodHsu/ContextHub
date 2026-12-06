using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class ProjectTreeAccountTests
{
    [Fact]
    public async Task Catalog_and_children_use_the_same_circuit_account_without_ambient_http_context()
    {
        var account = DashboardExportAccount.Require(CreatePrincipal());
        var transport = new TreeTransport();
        using var http = CreateClient(transport, new HttpContextAccessor());
        var api = new ContextHubApiClient(http);

        await api.GetProjectInformationProjectsAsync(true, account, CancellationToken.None);
        await api.GetProjectChildrenAsync("Project/Child", account, CancellationToken.None);

        transport.Requests.Select(request => (request.Tenant, request.User)).Should()
            .Equal((account.TenantId.ToString("D"), account.UserId.ToString("D")),
                (account.TenantId.ToString("D"), account.UserId.ToString("D")));
        transport.Requests.Select(request => request.Path).Should()
            .Equal("/api/projects/information/?includeInactive=True", "/api/projects/hierarchy/Project%2FChild");
    }

    [Fact]
    public async Task Both_project_tree_reads_reject_a_replaced_ambient_account()
    {
        var account = DashboardExportAccount.Require(CreatePrincipal());
        var transport = new TreeTransport();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = CreatePrincipal() } };
        try
        {
            using var http = CreateClient(transport, accessor);
            var api = new ContextHubApiClient(http);
            await FluentActions.Invoking(() => api.GetProjectInformationProjectsAsync(false, account, CancellationToken.None))
                .Should().ThrowAsync<UnauthorizedAccessException>();
            await FluentActions.Invoking(() => api.GetProjectChildrenAsync("Project/Child", account, CancellationToken.None))
                .Should().ThrowAsync<UnauthorizedAccessException>();
            transport.Requests.Should().BeEmpty();
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    [Fact]
    public async Task Project_tree_discards_the_delayed_snapshot_after_the_account_changes()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var oldUser = authentication.Account.UserId.ToString("D");
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedChildren = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new TreeTransport
        {
            Read = (path, user) =>
            {
                if (path.StartsWith("/api/projects/information/", StringComparison.Ordinal))
                {
                    ProjectInformationListItem[] projects =
                        [new(new(Guid.NewGuid(), "default", user == oldUser ? "Old private project" : "New private project",
                            string.Empty, DateTimeOffset.UtcNow), 1)];
                    return Task.FromResult(Json(projects));
                }
                if (user != oldUser) return Task.FromResult(Json(new ProjectHierarchyResult("default", [], DateTimeOffset.UtcNow)));
                requested.TrySetResult();
                return delayedChildren.Task;
            }
        };
        using var http = CreateClient(transport, new HttpContextAccessor());
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var initial = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ProjectTree>(ParameterView.Empty));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        (await renderer.Dispatcher.InvokeAsync(initial.ToHtmlString)).Should().NotContain("Old private project");

        await renderer.Dispatcher.InvokeAsync(() => authentication.ChangeAccount());
        delayedChildren.SetResult(Json(new ProjectHierarchyResult("default", [], DateTimeOffset.UtcNow)));
        await initial.QuiescenceTask;
        (await renderer.Dispatcher.InvokeAsync(initial.ToHtmlString)).Should().NotContain("Old private project");

        var current = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<ProjectTree>(ParameterView.Empty));
        (await renderer.Dispatcher.InvokeAsync(current.ToHtmlString)).Should().Contain("New private project");
        transport.Requests.Select(request => request.User).Should()
            .Equal(oldUser, oldUser, authentication.Account.UserId.ToString("D"), authentication.Account.UserId.ToString("D"));
    }

    private static ClaimsPrincipal CreatePrincipal() => new(new ClaimsIdentity(
    [
        new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
        new("contexthub:user_id", Guid.NewGuid().ToString("D"))
    ], "Cookies"));

    private static HttpClient CreateClient(TreeTransport transport, HttpContextAccessor accessor)
        => new(new DashboardActAsDelegatingHandler(accessor) { InnerHandler = transport })
        {
            BaseAddress = new Uri("https://contexthub.example.test")
        };

    private static HttpResponseMessage Json<T>(T value)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://contexthub.example.test/", "https://contexthub.example.test/project-tree");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private sealed class TreeTransport : HttpMessageHandler
    {
        public List<(string Path, string Tenant, string User)> Requests { get; } = [];
        public Func<string, string, Task<HttpResponseMessage>>? Read { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            var tenant = request.Headers.GetValues("X-ContextHub-Act-As-TenantId").Single();
            var user = request.Headers.GetValues("X-ContextHub-Act-As-UserId").Single();
            Requests.Add((path, tenant, user));
            return Read?.Invoke(path, user) ?? Task.FromResult(path.StartsWith("/api/projects/information/", StringComparison.Ordinal)
                ? Json(Array.Empty<ProjectInformationListItem>())
                : Json(new ProjectHierarchyResult("Project/Child", [], DateTimeOffset.UtcNow)));
        }
    }
}
