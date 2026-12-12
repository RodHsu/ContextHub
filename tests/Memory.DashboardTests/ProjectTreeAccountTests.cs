using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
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
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class ProjectTreeAccountTests
{
    [Fact]
    public async Task Legacy_project_catalog_read_retains_status_after_service_retries()
    {
        var transport = new WorkspaceTransport { CatalogStatus = HttpStatusCode.ServiceUnavailable };
        using var http = CreateClient(transport, new HttpContextAccessor());
        var api = new ContextHubApiClient(http);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => api.GetProjectInformationProjectsAsync(false, CancellationToken.None));

        ContextHubApiClient.GetInventoryHttpFailure(error)?.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        transport.Requests.Count.Should().BeGreaterThan(1);
        transport.Requests.Should().OnlyContain(request => request.Method == "GET" && request.Path == "/api/projects/information/");
    }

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
    public async Task Project_workspace_reads_and_updates_use_the_same_explicit_account_without_http_context()
    {
        var account = DashboardExportAccount.Require(CreatePrincipal());
        var transport = new WorkspaceTransport();
        using var http = CreateClient(transport, new HttpContextAccessor());
        var api = new ContextHubApiClient(http);
        const string projectId = "Project/Child";

        await api.GetProjectInformationProjectsAsync(false, account, CancellationToken.None);
        (await api.GetProjectInformationAsync(projectId, account, CancellationToken.None)).Should().BeNull();
        (await api.GetProjectChildrenAsync(projectId, account, CancellationToken.None)).ParentProjectId.Should().Be(projectId);
        await api.UpsertProjectInformationAsync(new(projectId, "Changed", "Description"), account, CancellationToken.None);
        await api.UpdateProjectLifecycleAsync(new(projectId, ProjectLifecycleAction.Archive), account, CancellationToken.None);
        await api.SetProjectChildrenAsync(new(projectId, ["Project/Grandchild"]), account, CancellationToken.None);

        transport.Requests.Select(request => request.Method + " " + request.Path).Should().Equal(
            "GET /api/projects/information/",
            "GET /api/projects/information/Project%2FChild",
            "GET /api/projects/hierarchy/Project%2FChild",
            "PUT /api/projects/information/Project%2FChild",
            "POST /api/projects/information/Project%2FChild/lifecycle",
            "PUT /api/projects/hierarchy/Project%2FChild");
        transport.Requests.Should().OnlyContain(request =>
            request.Tenant == account.TenantId.ToString("D") && request.User == account.UserId.ToString("D"));
        var bodies = transport.Requests.Where(request => request.Body.HasValue).Select(request => request.Body!.Value).ToArray();
        bodies[0].GetProperty("description").GetString().Should().Be("Description");
        bodies[1].GetProperty("action").GetInt32().Should().Be((int)ProjectLifecycleAction.Archive);
        bodies[2].GetProperty("childProjectIds").EnumerateArray().Select(value => value.GetString())
            .Should().Equal("Project/Grandchild");
    }

    [Theory]
    [InlineData(false, "Other/Parent", false)]
    [InlineData(true, "Other/Parent", false)]
    [InlineData(false, "team/ſ", true)]
    [InlineData(true, "team/ſ", true)]
    public async Task Project_hierarchy_reads_and_writes_require_the_requested_parent(
        bool useAccount, string returnedParent, bool equivalent)
    {
        const string requestedParent = "Team/S";
        var transport = new WorkspaceTransport { ReturnedHierarchyParent = returnedParent };
        using var http = CreateClient(transport, new HttpContextAccessor());
        var api = new ContextHubApiClient(http);
        var account = DashboardExportAccount.Require(CreatePrincipal());
        var update = new ProjectHierarchySetChildrenRequest(requestedParent, ["Team/Child"]);

        Task<ProjectHierarchyResult> Read() => useAccount
            ? api.GetProjectChildrenAsync(requestedParent, account, CancellationToken.None)
            : api.GetProjectChildrenAsync(requestedParent, CancellationToken.None);
        Task<ProjectHierarchyResult> Write() => useAccount
            ? api.SetProjectChildrenAsync(update, account, CancellationToken.None)
            : api.SetProjectChildrenAsync(update, CancellationToken.None);

        if (equivalent)
        {
            (await Read()).ParentProjectId.Should().Be(returnedParent);
            (await Write()).ParentProjectId.Should().Be(returnedParent);
        }
        else
        {
            await FluentActions.Invoking(Read).Should().ThrowAsync<InvalidOperationException>();
            await FluentActions.Invoking(Write).Should().ThrowAsync<InvalidOperationException>();
        }

        transport.Requests.Select(request => request.Method + " " + request.Path).Should()
            .Equal("GET /api/projects/hierarchy/Team%2FS", "PUT /api/projects/hierarchy/Team%2FS");
        transport.Requests.Should().OnlyContain(request => request.User == (useAccount ? account.UserId.ToString("D") : string.Empty));
    }

    [Theory]
    [InlineData(false, "Other/Project", false)]
    [InlineData(true, "Other/Project", false)]
    [InlineData(false, "team/ſ", true)]
    [InlineData(true, "team/ſ", true)]
    public async Task Project_workspace_only_accepts_information_for_the_requested_project(
        bool useAccount, string returnedProject, bool equivalent)
    {
        const string project = "Team/S";
        var transport = new WorkspaceTransport { ReturnedInformationProject = returnedProject };
        using var http = CreateClient(transport, new HttpContextAccessor());
        var api = new ContextHubApiClient(http);
        var account = DashboardExportAccount.Require(CreatePrincipal());
        var update = new ProjectInformationUpdateRequest(project, "Name", "Description");
        var lifecycle = new ProjectLifecycleUpdateRequest(project, ProjectLifecycleAction.Archive);

        async Task<string?> Read()
            => (useAccount
                ? await api.GetProjectInformationAsync(project, account, CancellationToken.None)
                : await api.GetProjectInformationAsync(project, CancellationToken.None))?.ProjectId;
        async Task<string> Write()
            => (useAccount
                ? await api.UpsertProjectInformationAsync(update, account, CancellationToken.None)
                : await api.UpsertProjectInformationAsync(update, CancellationToken.None)).ProjectId;
        async Task<string> Archive()
            => (useAccount
                ? await api.UpdateProjectLifecycleAsync(lifecycle, account, CancellationToken.None)
                : await api.UpdateProjectLifecycleAsync(lifecycle, CancellationToken.None)).ProjectId;

        if (equivalent)
        {
            (await Read()).Should().Be(returnedProject);
            (await Write()).Should().Be(returnedProject);
            (await Archive()).Should().Be(returnedProject);
        }
        else
        {
            var failures = new[]
            {
                await Record.ExceptionAsync(Read),
                await Record.ExceptionAsync(Write),
                await Record.ExceptionAsync(Archive)
            };
            failures.Should().OnlyContain(failure => failure is InvalidOperationException);
        }

        transport.Requests.Select(request => request.Method + " " + request.Path).Should().Equal(
            "GET /api/projects/information/Team%2FS",
            "PUT /api/projects/information/Team%2FS",
            "POST /api/projects/information/Team%2FS/lifecycle");
        transport.Requests.Should().OnlyContain(request => request.User == (useAccount ? account.UserId.ToString("D") : string.Empty));
    }

    [Fact]
    public async Task Project_workspace_does_not_send_a_mutation_for_a_replaced_account()
    {
        var account = DashboardExportAccount.Require(CreatePrincipal());
        var transport = new WorkspaceTransport();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = CreatePrincipal() } };
        try
        {
            using var http = CreateClient(transport, accessor);
            var api = new ContextHubApiClient(http);
            await FluentActions.Invoking(() => api.UpsertProjectInformationAsync(new("Project/Child", "Name", "Description"),
                    account, CancellationToken.None)).Should().ThrowAsync<UnauthorizedAccessException>();
            await FluentActions.Invoking(() => api.UpdateProjectLifecycleAsync(new("Project/Child", ProjectLifecycleAction.Hide),
                    account, CancellationToken.None)).Should().ThrowAsync<UnauthorizedAccessException>();
            await FluentActions.Invoking(() => api.SetProjectChildrenAsync(new("Project/Child", []),
                    account, CancellationToken.None)).Should().ThrowAsync<UnauthorizedAccessException>();
            transport.Requests.Should().BeEmpty();
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    [Fact]
    public async Task Project_workspace_discards_a_delayed_background_after_the_account_changes()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var previous = authentication.Account;
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<ProjectInformationResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hierarchyAccounts = new List<DashboardExportAccount>();
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) =>
        {
            if (method is nameof(IContextHubApiClient.GetCanonicalTagQualityAsync) or nameof(IContextHubApiClient.GetBoundCanonicalTagQualityAsync))
                return Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>?>([]);

            var account = (DashboardExportAccount)args[1]!;
            return method switch
            {
                nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) =>
                    Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([new(Information(account), 1)]),
                nameof(IContextHubApiClient.GetProjectInformationAsync) => ReadInformationAsync(account),
                nameof(IContextHubApiClient.GetProjectChildrenAsync) => ReadHierarchyAsync(account),
                _ => throw new InvalidOperationException(method)
            };
        };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton(api)
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());

        var first = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ProjectInformation>(ParameterView.Empty));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.Dispatcher.InvokeAsync(() => authentication.ChangeAccount());
        delayed.SetResult(Information(previous));
        await first.QuiescenceTask;
        (await renderer.Dispatcher.InvokeAsync(first.ToHtmlString)).Should().NotContain("Old confidential background");
        hierarchyAccounts.Should().BeEmpty();

        var current = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<ProjectInformation>(ParameterView.Empty));
        (await renderer.Dispatcher.InvokeAsync(current.ToHtmlString)).Should().Contain("New scoped background");
        hierarchyAccounts.Should().Equal(authentication.Account);

        ProjectInformationResult Information(DashboardExportAccount account)
            => new(Guid.Empty, "default", "Test project",
                account == previous ? "Old confidential background" : "New scoped background", DateTimeOffset.UtcNow);

        Task<ProjectInformationResult?> ReadInformationAsync(DashboardExportAccount account)
        {
            if (account != previous) return Task.FromResult<ProjectInformationResult?>(Information(account));
            requested.TrySetResult();
            return delayed.Task;
        }

        Task<ProjectHierarchyResult> ReadHierarchyAsync(DashboardExportAccount account)
        {
            hierarchyAccounts.Add(account);
            return Task.FromResult(new ProjectHierarchyResult("default", [], DateTimeOffset.UtcNow));
        }
    }

    [Fact]
    public async Task Project_tree_drops_the_snapshot_and_rejects_a_late_reload_after_role_demotion()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState { IsAdmin = true };
        var pending = new TaskCompletionSource<ProjectHierarchyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var project = new ProjectInformationListItem(new(Guid.NewGuid(), "default", "Previously visible tree node", string.Empty, DateTimeOffset.UnixEpoch), 0);
        var childrenReads = 0;
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, _) => method switch
        {
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([project]),
            nameof(IContextHubApiClient.GetProjectChildrenAsync) => ReadChildrenAsync(),
            _ => throw new InvalidOperationException(method)
        };
        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<AuthenticationStateProvider>(authentication).BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ProjectTree>();
        renderer.Elements().Should().Contain(element => element.Tag == "h2" && element.Text.Trim() == project.Information.DisplayName);

        var reload = ClickReloadAsync();
        try
        {
            await reloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                authentication.IsAdmin = false;
                authentication.NotifyCurrentAccount();
            });
            await renderer.FlushAsync();
            renderer.Elements().Should().NotContain(element => element.Tag == "h2" && element.Text.Trim() == project.Information.DisplayName);
            pending.SetResult(new ProjectHierarchyResult("default", [], DateTimeOffset.UnixEpoch));
            await reload.WaitAsync(TimeSpan.FromSeconds(5));
            await ClickReloadAsync();
            childrenReads.Should().Be(2);
            renderer.Elements().Should().NotContain(element => element.Tag == "h2" && element.Text.Trim() == project.Information.DisplayName);
            renderer.Elements().Should().Contain(element => element.Text.Contains("請確認登入帳號具有管理員權限", StringComparison.Ordinal));
        }
        finally
        {
            pending.TrySetCanceled();
            await reload;
        }

        Task ClickReloadAsync() => renderer.DispatchAsync(renderer.Elements().Single(element =>
            element.Tag == "button" && element.Text.Trim() == "重新載入"), "onclick", new MouseEventArgs());

        Task<ProjectHierarchyResult> ReadChildrenAsync()
        {
            if (++childrenReads == 1) return Task.FromResult(new ProjectHierarchyResult("default", [], DateTimeOffset.UnixEpoch));
            reloadStarted.TrySetResult();
            return pending.Task;
        }
    }

    [Fact]
    public async Task Project_tree_discards_the_delayed_snapshot_after_the_account_changes()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState { IsAdmin = true };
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

    [Fact]
    public async Task Project_tree_keeps_current_rights_when_a_previous_projects_read_finishes_late()
    {
        const string firstProject = "Project/First";
        const string secondProject = "Project/Second";
        const string firstExplanation = "Rights for the previous project";
        const string secondExplanation = "Rights for the selected project";
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState { IsAdmin = true };
        var account = authentication.Account;
        var requested = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<EffectiveRightsResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rightsProjects = new List<string>();
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
        {
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) =>
                Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([Project(firstProject), Project(secondProject)]),
            nameof(IContextHubApiClient.GetProjectChildrenAsync) =>
                Task.FromResult(new ProjectHierarchyResult((string)args[0]!, [], DateTimeOffset.UnixEpoch)),
            nameof(IContextHubApiClient.GetCurrentProjectRightsAsync) =>
                ReadRights((string)args[0]!, (IReadOnlyList<string>)args[1]!, (DashboardExportAccount)args[2]!, (CancellationToken)args[3]!),
            _ => throw new InvalidOperationException(method)
        };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton(api)
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ProjectTree>();
        await SelectProjectAsync(firstProject);
        var firstRead = SubmitRightsAsync();
        try
        {
            var token = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            token.IsCancellationRequested.Should().BeFalse();
            await SelectProjectAsync(secondProject);
            token.IsCancellationRequested.Should().BeTrue();

            await SubmitRightsAsync();
            firstRead.IsCompleted.Should().BeFalse();
            renderer.Elements().Should().Contain(element => element.Tag == "dd" && element.Text == secondExplanation);

            delayed.SetResult(Rights(firstProject, firstExplanation));
            await firstRead.WaitAsync(TimeSpan.FromSeconds(5));
            renderer.Elements().Where(element => element.Tag == "dd").Select(element => element.Text)
                .Should().ContainSingle(text => text == secondExplanation).And.NotContain(firstExplanation);
            rightsProjects.Should().Equal(firstProject, secondProject);
        }
        finally
        {
            delayed.TrySetResult(null);
            await firstRead.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Task SelectProjectAsync(string projectId) => renderer.DispatchAsync(renderer.Elements().Single(element =>
            element.Tag == "button" && element.Attribute("class") is string cssClass &&
            cssClass.StartsWith("project-tree-row", StringComparison.Ordinal) &&
            element.Text.Contains(projectId, StringComparison.Ordinal)), "onclick", new MouseEventArgs());

        Task SubmitRightsAsync() => renderer.DispatchAsync(renderer.Elements().Single(element =>
            element.Tag == "form" && (string?)element.Attribute("aria-label") == "查核目前專案權限"), "onsubmit", EventArgs.Empty);

        static ProjectInformationListItem Project(string projectId)
            => new(new(Guid.NewGuid(), projectId, projectId, string.Empty, DateTimeOffset.UnixEpoch), 0);

        EffectiveRightsResult Rights(string projectId, string explanation)
            => new(projectId, account.UserId.ToString("D"), new(2, 3, 4, 5),
                [new("read", true, "Project", [], explanation)]);

        Task<EffectiveRightsResult?> ReadRights(string projectId, IReadOnlyList<string> rights,
            DashboardExportAccount caller, CancellationToken token)
        {
            caller.Should().Be(account);
            rights.Should().Equal("read");
            rightsProjects.Add(projectId);
            if (projectId == firstProject)
            {
                requested.SetResult(token);
                // Let the old response complete even after the selected project's request was canceled.
                return delayed.Task;
            }
            projectId.Should().Be(secondProject);
            return Task.FromResult<EffectiveRightsResult?>(Rights(secondProject, secondExplanation));
        }
    }

    [Fact]
    public async Task Project_tree_joins_visible_relations_by_project_identity_and_keeps_catalog_spelling()
    {
        const string parent = "Team/Root";
        const string catalogChild = "Team/S";
        const string equivalentChild = "Team/ſ";
        const string otherRoot = "Team/S-1";
        const string unavailable = "Unavailable/Project";
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState { IsAdmin = true };
        var account = authentication.Account;
        var childSpelling = catalogChild;
        var hierarchyRequests = new List<string>();
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
        {
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Catalog((DashboardExportAccount)args[1]!),
            nameof(IContextHubApiClient.GetProjectChildrenAsync) => Children((string)args[0]!, (DashboardExportAccount)args[1]!),
            _ => throw new InvalidOperationException(method)
        };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton(api)
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ProjectTree>();

        renderer.Elements().Where(element => Equals(element.Attribute("class"), "metric-value")).Select(element => element.Text.Trim())
            .Should().Equal("3", "2", "1", "0");
        renderer.Elements().Where(element => Equals(element.Attribute("class"), "project-tree-branch")).Select(element => element.Attribute("style")).Should().Equal("--tree-depth: 0", "--tree-depth: 1", "--tree-depth: 0");
        var visibleChild = Rows().Single(element => element.Text.Contains("Child project", StringComparison.Ordinal));
        visibleChild.Text.Should().Contain(catalogChild).And.NotContain(equivalentChild);
        renderer.Elements().Should().NotContain(element => element.Text.Contains(unavailable, StringComparison.Ordinal));

        await renderer.DispatchAsync(visibleChild, "onclick", new MouseEventArgs());
        SelectedChildSpelling(catalogChild);

        childSpelling = equivalentChild;
        await renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "重新載入"),
            "onclick", new MouseEventArgs());
        SelectedChildSpelling(equivalentChild);
        hierarchyRequests.Should().Equal(parent, catalogChild, otherRoot, parent, equivalentChild, otherRoot);

        Task<IReadOnlyList<ProjectInformationListItem>> Catalog(DashboardExportAccount caller)
        {
            caller.Should().Be(account);
            return Task.FromResult<IReadOnlyList<ProjectInformationListItem>>(
                [Project(parent, "Parent project"), Project(childSpelling, "Child project"), Project(otherRoot, "Other root")]);
        }

        Task<ProjectHierarchyResult> Children(string projectId, DashboardExportAccount caller)
        {
            caller.Should().Be(account);
            hierarchyRequests.Add(projectId);
            return Task.FromResult(new ProjectHierarchyResult(projectId,
                projectId == parent ? [equivalentChild, "team/ſ", unavailable] : [], DateTimeOffset.UnixEpoch));
        }

        IEnumerable<WorkItemEditorElement> Rows() => renderer.Elements().Where(element => element.Tag == "button" &&
            element.Attribute("class") is string css && css.StartsWith("project-tree-row", StringComparison.Ordinal));

        void SelectedChildSpelling(string expected)
        {
            renderer.Elements().Single(element => element.Tag == "h2").Text.Should().Be("Child project");
            renderer.Elements().Single(element => element.Tag == "a" && element.Text.Trim() == "專案工作區").Attribute("href")
                .Should().Be($"/project-information?projectId={Uri.EscapeDataString(expected)}");
        }

        static ProjectInformationListItem Project(string projectId, string name)
            => new(new(Guid.NewGuid(), projectId, name, string.Empty, DateTimeOffset.UnixEpoch), 0);
    }

    private static ClaimsPrincipal CreatePrincipal() => new(new ClaimsIdentity(
    [
        new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
        new("contexthub:user_id", Guid.NewGuid().ToString("D"))
    ], "Cookies"));

    private static HttpClient CreateClient(HttpMessageHandler transport, HttpContextAccessor accessor)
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

    private sealed class WorkspaceTransport : HttpMessageHandler
    {
        public List<(string Method, string Path, string Tenant, string User, JsonElement? Body)> Requests { get; } = [];
        public string ReturnedHierarchyParent { get; init; } = "Project/Child";
        public string? ReturnedInformationProject { get; init; }
        public HttpStatusCode? CatalogStatus { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var tenant = request.Headers.TryGetValues("X-ContextHub-Act-As-TenantId", out var tenantValues) ? tenantValues.Single() : string.Empty;
            var user = request.Headers.TryGetValues("X-ContextHub-Act-As-UserId", out var userValues) ? userValues.Single() : string.Empty;
            JsonElement? body = request.Content is null ? null : await request.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Requests.Add((request.Method.Method, path, tenant, user, body));

            if (path == "/api/projects/information/")
                return CatalogStatus is { } status ? new(status) : Json(Array.Empty<ProjectInformationListItem>());
            if (path.StartsWith("/api/projects/hierarchy/", StringComparison.Ordinal))
                return Json(new ProjectHierarchyResult(ReturnedHierarchyParent, [], DateTimeOffset.UtcNow));
            if (request.Method == HttpMethod.Get && ReturnedInformationProject is null) return new(HttpStatusCode.NotFound);
            return Json(new ProjectInformationResult(Guid.NewGuid(), ReturnedInformationProject ?? "Project/Child",
                "Synthetic project", "Description", DateTimeOffset.UtcNow));
        }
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
