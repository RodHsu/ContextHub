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

    [Theory]
    [InlineData("late-put")]
    [InlineData("late-get")]
    [InlineData("read-forbidden")]
    [InlineData("restarted-reload-forbidden")]
    [InlineData("restarted-reload-ok")]
    public async Task Project_details_save_never_displays_an_old_result_after_scope_changes_or_read_is_denied(string scenario)
    {
        const string firstId = "project-one";
        const string secondId = "project-two";
        const string draft = "Edited synthetic description";
        var first = new ProjectInformationResult(Guid.NewGuid(), firstId, "Original first name", "Original first body", DateTimeOffset.UnixEpoch);
        var second = new ProjectInformationResult(Guid.NewGuid(), secondId, "Independent second name", "Independent second body", DateTimeOffset.UnixEpoch);
        var committed = first with { Description = draft, UpdatedAt = DateTimeOffset.UnixEpoch.AddHours(1) };
        var latest = committed with
        {
            DisplayName = scenario == "restarted-reload-ok" ? " Independently updated first name  " : "Independently updated first name",
            Description = scenario == "restarted-reload-ok" ? "  Independently updated first body " : "Independently updated first body",
            UpdatedAt = committed.UpdatedAt.AddHours(1)
        };
        var afterRestart = scenario is "restarted-reload-forbidden" or "restarted-reload-ok";
        var readsAfterWrite = 0;
        var putStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var latePut = new TaskCompletionSource<ProjectInformationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateRead = new TaskCompletionSource<ProjectInformationResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHierarchy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new ConcurrentQueue<string>();
        var writes = new ConcurrentQueue<ProjectInformationUpdateRequest>();
        var auth = new SyntheticWorkspaceMember();
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) =>
        {
            Assert.Equal(auth.Account, Assert.IsType<DashboardExportAccount>(args[^2]));
            switch (method)
            {
                case nameof(IContextHubApiClient.GetProjectInformationProjectsAsync):
                    return Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([new(first, 1), new(second, 1)]);
                case nameof(IContextHubApiClient.GetProjectInformationAsync):
                    var projectId = Assert.IsType<string>(args[0]);
                    reads.Enqueue(projectId);
                    if (projectId == firstId && writes.IsEmpty) return Task.FromResult<ProjectInformationResult?>(first);
                    if (projectId == secondId) return Task.FromResult<ProjectInformationResult?>(second);
                    Assert.Equal(firstId, projectId);
                    if (afterRestart)
                    {
                        if (++readsAfterWrite == 3 && scenario == "restarted-reload-forbidden")
                            throw new HttpRequestException("Synthetic scope removed during reload.", null, System.Net.HttpStatusCode.Forbidden);
                        return Task.FromResult<ProjectInformationResult?>(latest);
                    }

                    readStarted.SetResult();
                    return lateRead.Task;
                case nameof(IContextHubApiClient.UpsertProjectInformationAsync):
                    writes.Enqueue(Assert.IsType<ProjectInformationUpdateRequest>(args[0]));
                    putStarted.SetResult();
                    return latePut.Task;
                case nameof(IContextHubApiClient.GetProjectChildrenAsync):
                    var parent = Assert.IsType<string>(args[0]);
                    if (parent == secondId) secondHierarchy.SetResult();
                    return Task.FromResult(new ProjectHierarchyResult(parent, [], DateTimeOffset.UnixEpoch));
                case nameof(IContextHubApiClient.GetBoundCanonicalTagQualityAsync):
                    return Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>>([]);
                case nameof(IContextHubApiClient.GetMemoryCanonicalTagBindingsAsync):
                    return Task.FromResult<MemoryCanonicalTagBindingsResult?>(null);
                default:
                    throw new InvalidOperationException($"Unexpected project workspace method {method}.");
            }
        };

        var navigation = new RouteEpochNavigation(Route(firstId, false));
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(auth)
            .AddSingleton(api)
            .AddSingleton<NavigationManager>(navigation)
            .AddSupplyValueFromQueryProvider()
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var timeout = TimeSpan.FromSeconds(8);
        await renderer.MountAsync<ProjectInformation>().WaitAsync(timeout);
        await PressAsync("編輯內容", "Edit details");
        var description = renderer.Elements().Single(item => item.Tag == "textarea");
        await renderer.DispatchAsync(description, "oninput", new ChangeEventArgs { Value = draft });
        var save = PressAsync("儲存變更", "Save changes");
        try
        {
            await putStarted.Task.WaitAsync(timeout);
            if (afterRestart)
            {
                latePut.SetResult(committed);
                await save.WaitAsync(timeout);
                await PressAsync("停止查核並保留草稿", "Stop checking and keep the draft");
                await PressAsync("以目前資料重新開始編輯", "Start editing from current details");
                Assert.True(HasPreviousDraft());
                Assert.True(DetailsSaveButton().Disabled);

                await PressAsync("重新載入", "Reload");
                Assert.Equal(new[] { firstId, firstId, firstId, firstId }, reads.ToArray());
                Assert.Equal(new ProjectInformationUpdateRequest(firstId, first.DisplayName, draft), Assert.Single(writes));

                if (scenario == "restarted-reload-forbidden")
                {
                    Assert.False(HasPreviousDraft());
                    Assert.DoesNotContain(renderer.Elements(), item => item.Text.Contains(draft, StringComparison.Ordinal) ||
                        Equals(item.Attribute("value"), draft) || Equals(item.Attribute("value"), latest.DisplayName));
                    Assert.DoesNotContain(renderer.Elements(), item => item.Text.Contains(latest.Description, StringComparison.Ordinal) ||
                        Equals(item.Attribute("value"), latest.Description));
                    Assert.True(DetailsSaveButton().Disabled);
                    return;
                }

                Assert.True(HasPreviousDraft());
                await PressAsync("編輯內容", "Edit details");
                Assert.True(DetailsSaveButton().Disabled);
                Assert.Equal(latest.DisplayName, DetailsNameInput().Attribute("value"));
                var currentDescription = renderer.Elements().Single(item => item.Tag == "textarea" && !item.Attributes.ContainsKey("readonly"));
                await renderer.DispatchAsync(currentDescription, "oninput", new ChangeEventArgs { Value = latest.Description.Trim() });
                await renderer.DispatchAsync(DetailsNameInput(), "oninput", new ChangeEventArgs { Value = latest.DisplayName.Trim() });
                Assert.True(DetailsSaveButton().Disabled);
                await renderer.DispatchAsync(DetailsNameInput(), "oninput", new ChangeEventArgs { Value = "A separately changed current title" });
                Assert.False(DetailsSaveButton().Disabled);
                Assert.Single(writes);
                return;
            }

            if (scenario != "late-put")
            {
                latePut.SetResult(committed);
                await readStarted.Task.WaitAsync(timeout);
            }

            if (scenario == "read-forbidden")
            {
                lateRead.SetException(new HttpRequestException("Synthetic project read denied.", null, System.Net.HttpStatusCode.Forbidden));
                await save.WaitAsync(timeout);
                Assert.Equal(new[] { firstId, firstId }, reads.ToArray());
                Assert.Equal(string.Empty, (renderer.Elements().Single(item => item.Tag == "select" &&
                    Equals(item.Attribute("class"), "project-select")).Attribute("value") ?? string.Empty).ToString());
            }
            else
            {
                await renderer.Dispatcher.InvokeAsync(() => navigation.Rebind(Route(secondId, false)));
                await secondHierarchy.Task.WaitAsync(timeout);
                if (scenario == "late-put") latePut.SetResult(committed);
                else lateRead.SetResult(committed);
                await save.WaitAsync(timeout);
                Assert.Equal(scenario == "late-put" ? new[] { firstId, secondId } : new[] { firstId, firstId, secondId }, reads.ToArray());
                Assert.Contains(renderer.Elements(), item => item.Tag == "input" && Equals(item.Attribute("value"), second.DisplayName));
            }

            await renderer.FlushAsync();
            Assert.DoesNotContain(renderer.Elements(), item =>
                item.Tag == "textarea" && (item.Text.Contains(draft, StringComparison.Ordinal) || Equals(item.Attribute("value"), draft)));
            Assert.DoesNotContain(renderer.Elements(), item => item.Tag == "button" && item.Text.Trim() is "查核專案資料" or "Check project details");
            Assert.Equal(new ProjectInformationUpdateRequest(first.ProjectId, first.DisplayName, draft), Assert.Single(writes));
        }
        finally
        {
            latePut.TrySetCanceled();
            lateRead.TrySetCanceled();
            await save.WaitAsync(timeout);
        }

        WorkItemEditorElement Button(string zh, string en)
            => renderer.Elements().Single(item => item.Tag == "button" && (item.Text.Trim() == zh || item.Text.Trim() == en));

        WorkItemEditorElement DetailsSaveButton() => Button("儲存變更", "Save changes");

        WorkItemEditorElement DetailsNameInput()
            => renderer.Elements().Single(item => item.Tag == "input" && Equals(item.Attribute("placeholder"), "ContextHub"));

        bool HasPreviousDraft() => renderer.Elements().Any(item => item.Tag == "section" &&
            item.Attribute("aria-label") is "先前草稿（僅供複製）" or "Previous draft (copy only)");

        Task PressAsync(string zh, string en)
            => renderer.DispatchAsync(Button(zh, en), "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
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
