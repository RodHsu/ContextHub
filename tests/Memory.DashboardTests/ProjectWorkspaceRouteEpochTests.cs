using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Claims;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class ProjectWorkspaceRouteEpochTests
{
    [Theory]
    [InlineData("initial-opt-out")]
    [InlineData("initial-same-filter")]
    [InlineData("checkbox-and-new-project")]
    public async Task Late_inclusive_directory_never_reads_an_old_project_after_route_changes(string scenario)
    {
        const string archivedId = "archived-fixture";
        const string oldActiveId = "old-active-fixture";
        const string currentId = "current-fixture";
        var checkboxPending = scenario == "checkbox-and-new-project";
        var keepFilter = scenario == "initial-same-filter";
        var now = DateTimeOffset.UnixEpoch;
        var archived = Info(archivedId) with { ArchivedAt = now, SafeDeleteEligibleAt = now.AddDays(7) };
        var oldActive = Info(oldActiveId);
        var current = Info(currentId);
        IReadOnlyList<ProjectInformationListItem> stale = [new(archived, 1), new(oldActive, 1)];
        IReadOnlyList<ProjectInformationListItem> fresh = [new(current, 1)];
        var delayed = new TaskCompletionSource<IReadOnlyList<ProjectInformationListItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource<IReadOnlyList<ProjectInformationListItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var currentHierarchy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<string>();
        var auth = new SyntheticWorkspaceMember();
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        var lists = 0;
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) =>
        {
            Assert.Equal(auth.Account, Assert.IsType<DashboardExportAccount>(args[^2]));
            switch (method)
            {
                case nameof(IContextHubApiClient.GetProjectInformationProjectsAsync):
                    var includeInactive = Assert.IsType<bool>(args[0]);
                    calls.Enqueue($"list:{includeInactive}");
                    var request = Interlocked.Increment(ref lists);
                    if (checkboxPending && request == 1)
                        return Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([new(oldActive, 1)]);
                    if (request == (checkboxPending ? 2 : 1))
                    {
                        Assert.True(includeInactive);
                        delayedStarted.TrySetResult();
                        return delayed.Task;
                    }
                    Assert.Equal(keepFilter, includeInactive);
                    nextStarted.TrySetResult();
                    return next.Task;
                case nameof(IContextHubApiClient.GetProjectInformationAsync):
                    var id = Assert.IsType<string>(args[0]);
                    calls.Enqueue($"detail:{id}");
                    return Task.FromResult<ProjectInformationResult?>(id == archivedId ? archived : id == oldActiveId ? oldActive : current);
                case nameof(IContextHubApiClient.GetProjectChildrenAsync):
                    var parentId = Assert.IsType<string>(args[0]);
                    if (parentId == currentId)
                        currentHierarchy.TrySetResult();
                    return Task.FromResult(new ProjectHierarchyResult(parentId, [], now));
                case nameof(IContextHubApiClient.GetBoundCanonicalTagQualityAsync):
                    return Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>>([]);
                default:
                    throw new InvalidOperationException($"Unexpected workspace call: {method}");
            }
        };

        var navigation = new RouteEpochNavigation(Route(checkboxPending ? oldActiveId : archivedId, !checkboxPending));
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(auth)
            .AddSingleton(api)
            .AddSingleton<NavigationManager>(navigation)
            .AddSupplyValueFromQueryProvider()
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var timeout = TimeSpan.FromSeconds(8);
        var mount = renderer.MountAsync<ProjectInformation>();
        Task? checkbox = null;
        try
        {
            if (checkboxPending)
            {
                await mount.WaitAsync(timeout);
                var toggle = renderer.Elements().SkipWhile(item => !Equals(item.Attribute("class"), "inactive-toggle"))
                    .Skip(1).First(item => item.Tag == "input" && Equals(item.Attribute("type"), "checkbox"));
                checkbox = renderer.DispatchAsync(toggle, "onchange", new ChangeEventArgs { Value = true });
            }
            await delayedStarted.Task.WaitAsync(timeout);
            await renderer.Dispatcher.InvokeAsync(() => navigation.Rebind(Route(currentId, keepFilter)));
            await nextStarted.Task.WaitAsync(timeout);

            // Both responses arrive after the real query change. Only its current directory may lead to a detail request.
            delayed.SetResult(stale);
            next.SetResult(fresh);
            await Task.WhenAll(mount, checkbox ?? Task.CompletedTask, currentHierarchy.Task).WaitAsync(timeout);
            await renderer.FlushAsync();
        }
        finally
        {
            delayed.TrySetResult(stale);
            next.TrySetResult(fresh);
        }

        string[] expected = checkboxPending
            ? ["list:False", $"detail:{oldActiveId}", "list:True", "list:False", $"detail:{currentId}"]
            : ["list:True", $"list:{keepFilter}", $"detail:{currentId}"];
        Assert.Equal(expected, calls.ToArray());
        var picker = renderer.Elements().Single(element => element.Tag == "select" && Equals(element.Attribute("class"), "project-select"));
        Assert.Equal(currentId, picker.Attribute("value") as string);
        Assert.DoesNotContain(renderer.Elements(), element => element.Tag == "option" && Equals(element.Attribute("value"), archivedId));

        ProjectInformationResult Info(string id) => new(Guid.Empty, id, id, $"Read-only response for {id}", now);
    }

    private static string Route(string projectId, bool includeInactive)
        => $"/project-information?projectId={Uri.EscapeDataString(projectId)}{(includeInactive ? "&includeInactive=true" : string.Empty)}";

    private sealed class RouteEpochNavigation : NavigationManager
    {
        private const string BaseAddress = "https://context-hub.example.test/";

        public RouteEpochNavigation(string path)
            => Initialize(BaseAddress, new Uri(new Uri(BaseAddress), path).ToString());

        public void Rebind(string path)
        {
            Uri = ToAbsoluteUri(path).ToString();
            NotifyLocationChanged(isInterceptedLink: false);
        }
    }

    private sealed class SyntheticWorkspaceMember : AuthenticationStateProvider
    {
        private readonly ClaimsPrincipal _principal = new(new ClaimsIdentity([
            new(ClaimTypes.Name, "synthetic-workspace-member"), new(ClaimTypes.Role, "Member"),
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")), new("contexthub:user_id", Guid.NewGuid().ToString("D"))
        ], "test"));

        public DashboardExportAccount Account => DashboardExportAccount.Require(_principal);
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(_principal));
    }
}
