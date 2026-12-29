using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class ProjectWorkItemEditorPageTests
{
    [Fact]
    public async Task Stored_development_filter_is_independent_of_execution_status_and_remains_writable()
    {
        var api = new Api();
        var stored = api.First with { Status = ProjectWorkItemStatus.Pending, DefinitionState = ProjectWorkItemDefinitionState.InDevelopment };
        var requests = new List<ProjectWorkItemListRequest>();
        api.ReadList = (request, _) =>
        {
            requests.Add(request);
            return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>([stored]);
        };
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("work-items-project", "ContextHub");
        await ChangeFilterAsync(renderer, "篩選成熟度", "InDevelopment");
        requests.Last().Status.Should().BeNull();
        requests.Last().DefinitionState.Should().Be(stored.DefinitionState);
        renderer.Elements().Should().Contain(element => Equals(element.Attribute("data-testid"), $"work-item-select-{stored.Id:N}"));
        WorkItemMaturityDisplay.Values.Should().HaveCount(6).And.Contain(stored.DefinitionState);
    }

    [Fact]
    public async Task Catalog_list_counts_and_creation_use_the_signed_in_account_across_an_identity_change()
    {
        var api = new Api { CreateReceiptProject = "Other" };
        using var services = Services(api);
        var originalAuth = Auth();
        var originalAccount = DashboardExportAccount.Require((await originalAuth).User);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(originalAuth));
        await renderer.ChangeAsync("work-items-project", "ContextHub");
        api.PageAccounts.Select(call => call.Operation).Should().Contain(["catalog", "list", "counts"]);
        api.PageAccounts.Should().OnlyContain(call => call.Account == originalAccount);

        api.PageAccounts.Clear();
        var newAuth = Auth();
        var newAccount = DashboardExportAccount.Require((await newAuth).User);
        await renderer.UpdateAsync(Parameters(newAuth));
        await renderer.ClickAsync("work-items-compose");
        await renderer.ChangeAsync("work-items-create-title", "Keep this draft if the receipt is out of scope");
        await renderer.ClickAsync("work-items-create-submit");

        api.PageAccounts.Select(call => call.Operation).Should().Contain(["catalog", "list", "create"]);
        api.PageAccounts.Should().OnlyContain(call => call.Account == newAccount);
        api.Creates.Should().ContainSingle().Which.ProjectId.Should().Be("ContextHub");
        renderer.Find("work-items-create-title").Attribute("value").Should().Be("Keep this draft if the receipt is out of scope");
        renderer.Elements().Should().Contain(element => element.Text.Contains("建立結果未確認"));
    }

    [Fact]
    public async Task Actual_page_dispatches_versioned_save_and_updates_its_list_from_the_bound_receipt()
    {
        var api = new Api(); using var services = Services(api);
        var auth = Auth();
        await using var renderer = Renderer(services); await renderer.MountAsync<PageHost>(Parameters(auth));
        await renderer.ChangeAsync("editor-title", "saved-draft"); await renderer.ClickAsync("editor-save");
        api.Command!.ExpectedRevision.Should().Be(7); api.Command.WorkItemId.Should().Be(api.First.Id);
        api.Command.Patch.Title.Should().Be("saved-draft"); api.LegacyWrites.Should().Be(0);
        var account = DashboardExportAccount.Require((await auth).User);
        api.EditAccounts.Should().Equal(account, account);
        renderer.Find($"work-item-select-{api.First.Id:N}").Text.Should().Contain("saved-draft");
    }

    [Fact]
    public async Task Concurrent_list_denial_takes_precedence_over_a_transient_failure_and_clears_old_rows()
    {
        var api = new Api();
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ClickAsync($"work-item-select-{api.First.Id:N}");
        await renderer.ChangeAsync("editor-title", "private previous draft");
        api.ReadList = (request, _) => Task.FromException<IReadOnlyList<ProjectWorkItemResult>>(new HttpRequestException(
            "internal diagnostic", null, request.ProjectId == "ContextHub" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Forbidden));

        await renderer.ClickAsync("work-items-refresh");

        var elements = renderer.Elements();
        elements.Single(element => Equals(element.Attribute("role"), "alert")).Text.Should().Contain("403").And.NotContain("internal diagnostic");
        elements.Should().NotContain(element => ((string?)element.Attribute("data-testid") ?? string.Empty).StartsWith("work-item-select-", StringComparison.Ordinal) ||
            Equals(element.Attribute("data-testid"), "editor-title"));
        elements.Should().NotContain(element => element.Tag == "button" && element.Text.Trim() == "重試讀取這一頁");
    }

    [Fact]
    public async Task Delayed_count_denial_wins_over_a_transient_list_failure_in_the_same_project()
    {
        var api = new Api();
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("work-items-project", "ContextHub");
        await renderer.ChangeAsync("editor-title", "previous project draft");
        var pendingCounts = new TaskCompletionSource<ProjectWorkItemCounts?>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.ReadCounts = (_, _) => pendingCounts.Task;
        api.ReadList = (_, _) => Task.FromException<IReadOnlyList<ProjectWorkItemResult>>(new HttpRequestException(null, null, HttpStatusCode.ServiceUnavailable));

        var refresh = renderer.ClickAsync("work-items-refresh");
        await renderer.FlushAsync();
        try
        {
            renderer.Elements().Should().NotContain(element => element.Tag == "button" && element.Text.Trim() == "重試讀取這一頁");
            pendingCounts.SetException(new HttpRequestException(null, null, HttpStatusCode.Forbidden));
            await refresh.WaitAsync(TimeSpan.FromSeconds(5));
            var elements = renderer.Elements();
            elements.Single(element => Equals(element.Attribute("role"), "alert")).Text.Should().Contain("403").And.NotContain("503");
            elements.Should().NotContain(element => ((string?)element.Attribute("data-testid") ?? string.Empty).StartsWith("work-item-select-", StringComparison.Ordinal) ||
                Equals(element.Attribute("data-testid"), "editor-title"));
            elements.Should().NotContain(element => element.Tag == "button" && element.Text.Trim() == "重試讀取這一頁");
        }
        finally
        {
            pendingCounts.TrySetCanceled();
            await refresh;
        }
    }

    [Fact]
    public async Task A_new_session_for_the_same_user_rebinds_the_list_to_the_current_account()
    {
        var api = new Api();
        using var services = Services(api);
        await using var renderer = Renderer(services);
        var original = await Auth();
        await renderer.MountAsync<PageHost>(Parameters(Task.FromResult(original)));
        api.PageAccounts.Clear();
        var identity = new ClaimsIdentity(original.User.Claims, original.User.Identity!.AuthenticationType);
        identity.AddClaim(new Claim(DashboardExportAccount.SessionIdClaim, Guid.NewGuid().ToString("D")));
        var current = new ClaimsPrincipal(identity);

        await renderer.UpdateAsync(Parameters(Task.FromResult(new AuthenticationState(current))));

        var account = DashboardExportAccount.Require(current);
        api.PageAccounts.Select(call => call.Operation).Should().Contain(["catalog", "list"]);
        api.PageAccounts.Should().OnlyContain(call => call.Account == account);
    }

    [Fact]
    public async Task Same_scope_list_refresh_retains_draft_and_does_not_adopt_a_new_list_revision()
    {
        var api = new Api(); using var services = Services(api);
        await using var renderer = Renderer(services); await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("editor-title", "retained-draft");
        api.ListRevision = 99; await renderer.ClickAsync("work-items-refresh");
        renderer.Find("editor-title").Attributes["value"].Should().Be("retained-draft");
        renderer.Find("editor-original-revision").Text.Should().Contain("7");
        api.DetailReads.Should().Be(1);
        api.ApplyFailure = new SafeEditConflictException(SafeEditConflictCodes.StaleReadVersion, 99);
        await renderer.ClickAsync("editor-save");
        api.Command!.ExpectedRevision.Should().Be(7); api.Command.Patch.Title.Should().Be("retained-draft");
        renderer.Find("editor-title").Attributes["value"].Should().Be("retained-draft");
    }

    [Fact]
    public async Task Bounded_list_absence_does_not_rebind_the_selected_draft_to_another_target()
    {
        var api = new Api(); using var services = Services(api);
        await using var renderer = Renderer(services); await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("editor-title", "retained-outside-list");
        api.OmitFirstFromLists = true; await renderer.ClickAsync("work-items-refresh");
        renderer.Find("editor-title").Attributes["value"].Should().Be("retained-outside-list");
        renderer.Elements().Should().Contain(element => element.Text.Contains("不代表已失去存取權"));
        await renderer.ClickAsync("editor-save"); api.Command!.WorkItemId.Should().Be(api.First.Id);
    }

    [Fact]
    public async Task An_already_verified_same_subject_auth_refresh_keeps_the_existing_draft()
    {
        var api = new Api(); using var services = Services(api); var auth = Auth();
        await using var renderer = Renderer(services); await renderer.MountAsync<PageHost>(Parameters(auth));
        await renderer.ChangeAsync("editor-title", "retained-auth-draft"); var reads = api.Reads;
        await renderer.UpdateAsync(Parameters(Task.FromResult(await auth)));
        renderer.Find("editor-title").Attributes["value"].Should().Be("retained-auth-draft"); api.Reads.Should().Be(reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_anonymous_or_invalid_identity_invalidates_an_older_pending_authentication(bool partial)
    {
        var api = new Api(); using var services = Services(api);
        await using var renderer = Renderer(services);
        var old = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mounting = renderer.MountAsync<PageHost>(Parameters(old.Task)); await renderer.FlushAsync();
        var latest = new AuthenticationState(partial ? new(new ClaimsIdentity([new("contexthub:tenant_id", "invalid"), new(ClaimTypes.Name, "synthetic")], "synthetic-cookie"))
            : new(new ClaimsIdentity()));
        var updating = renderer.UpdateAsync(Parameters(Task.FromResult(latest))); await renderer.FlushAsync();
        old.SetResult(await Auth()); await Task.WhenAll(mounting, updating);
        api.Reads.Should().Be(0); api.Command.Should().BeNull();
        renderer.Elements().Should().NotContain(element => element.Attributes.ContainsKey("data-testid") && Equals(element.Attributes["data-testid"], "editor-title"));
    }

    [Fact]
    public async Task Project_selection_binds_the_new_actual_detail_before_any_edit()
    {
        var api = new Api(); using var services = Services(api);
        await using var renderer = Renderer(services); await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("editor-title", "old-project-unsaved");
        await renderer.ChangeAsync("work-items-project", "Other");
        renderer.Find("editor-title").Attributes["value"].Should().Be(api.Second.Title);
        await renderer.ChangeAsync("editor-title", "other-draft"); await renderer.ClickAsync("editor-save");
        api.Command!.ProjectId.Should().Be("Other"); api.Command.WorkItemId.Should().Be(api.Second.Id);
        api.Command.Patch.Title.Should().Be("other-draft"); api.LegacyWrites.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_typed_filters_apply_before_the_list_limit_in_either_order(bool statusFirst)
    {
        var api = new Api();
        var runningDraft = api.First with { Status = ProjectWorkItemStatus.InProgress, DefinitionState = ProjectWorkItemDefinitionState.Draft };
        var developing = runningDraft with { Id = Guid.NewGuid(), Title = "developing outside initial page", DefinitionState = ProjectWorkItemDefinitionState.InDevelopment };
        var runningReady = developing with { Id = Guid.NewGuid(), Title = "running ready outside initial page", DefinitionState = ProjectWorkItemDefinitionState.ReadyForDevelopment };
        var pendingReady = runningReady with { Id = Guid.NewGuid(), Title = "pending ready outside initial page", Status = ProjectWorkItemStatus.Pending };
        var rows = Enumerable.Range(0, 99).Select(index => api.First with { Id = Guid.NewGuid(), Title = $"Pending draft {index}" })
            .Prepend(runningDraft).Append(developing).Append(runningReady).Append(pendingReady).ToArray();
        var requests = new List<ProjectWorkItemListRequest>();
        api.ReadList = (request, _) =>
        {
            requests.Add(request);
            var matching = rows.Where(item => item.ProjectId == request.ProjectId &&
                (request.Status is null || item.Status == request.Status) && (request.DefinitionState is null || item.DefinitionState == request.DefinitionState));
            return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>(matching.Take(request.Limit).ToArray());
        };
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("work-items-project", "ContextHub");
        Visible(developing).Should().BeFalse();
        requests.Clear();

        if (statusFirst)
        {
            await ChangeFilterAsync(renderer, "篩選待辦狀態", ProjectWorkItemStatus.InProgress.ToString());
            await ChangeFilterAsync(renderer, "篩選成熟度", "InDevelopment");
        }
        else
        {
            await ChangeFilterAsync(renderer, "篩選成熟度", "InDevelopment");
            await ChangeFilterAsync(renderer, "篩選待辦狀態", ProjectWorkItemStatus.InProgress.ToString());
        }

        Visible(developing).Should().BeTrue();
        Visible(runningReady).Should().BeFalse();
        Visible(runningDraft).Should().BeFalse();
        Visible(pendingReady).Should().BeFalse();

        await ChangeFilterAsync(renderer, "篩選成熟度", string.Empty);
        Visible(developing).Should().BeTrue();
        Visible(runningReady).Should().BeTrue();
        Visible(runningDraft).Should().BeTrue();
        Visible(pendingReady).Should().BeFalse();
        ProjectWorkItemListRequest[] expectedRequests =
        [
            statusFirst ? new("ContextHub", Status: ProjectWorkItemStatus.InProgress, Limit: 101)
                : new("ContextHub", Limit: 101, DefinitionState: ProjectWorkItemDefinitionState.InDevelopment),
            new("ContextHub", Status: ProjectWorkItemStatus.InProgress, Limit: 101, DefinitionState: ProjectWorkItemDefinitionState.InDevelopment),
            new("ContextHub", Status: ProjectWorkItemStatus.InProgress, Limit: 101)
        ];
        requests.Should().Equal(expectedRequests);

        await ChangeFilterAsync(renderer, "篩選待辦狀態", string.Empty);
        await ChangeFilterAsync(renderer, "篩選成熟度", ProjectWorkItemDefinitionState.ReadyForDevelopment.ToString());
        Visible(pendingReady).Should().BeTrue();
        Visible(runningReady).Should().BeTrue();
        Visible(developing).Should().BeFalse();
        Filter(renderer, "篩選待辦狀態").Text.Should().Contain("已完成");
        api.CountProjects.Should().Equal("ContextHub");

        bool Visible(ProjectWorkItemResult item) => renderer.Elements().Any(element =>
            Equals(element.Attribute("data-testid"), $"work-item-select-{item.Id:N}"));
    }

    [Fact]
    public async Task Pagination_displays_the_next_scoped_window_without_rebinding_the_active_draft()
    {
        var api = new Api();
        var rows = Enumerable.Range(0, 100).Select(index => api.First with { Id = Guid.NewGuid(), Title = $"Work item {index}" })
            .Prepend(api.First).ToArray();
        var last = rows[^1];
        var requests = new List<ProjectWorkItemListRequest>();
        api.ReadList = (request, _) =>
        {
            requests.Add(request);
            return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>(rows.Where(item => item.ProjectId == request.ProjectId)
                .Skip(request.Offset).Take(request.Limit).ToArray());
        };
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        renderer.Elements().Should().Contain(element => element.Text.Contains("各專案第 1 頁"));
        await renderer.ChangeAsync("work-items-project", api.First.ProjectId);
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), $"work-item-select-{last.Id:N}"));
        await renderer.ChangeAsync("editor-title", "keep draft on a different list page");
        var detailReads = api.DetailReads;
        requests.Clear();

        await renderer.ClickAsync("work-items-next");
        renderer.Find($"work-item-select-{last.Id:N}").Text.Should().Contain(last.Title);
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), $"work-item-select-{api.First.Id:N}"));
        renderer.Find("editor-title").Attribute("value").Should().Be("keep draft on a different list page");
        renderer.Find("editor-original-revision").Text.Should().Contain("7");
        renderer.Find("work-items-next").Attribute("disabled").Should().Be(true);
        api.DetailReads.Should().Be(detailReads);

        await renderer.ClickAsync("work-items-previous");
        renderer.Find($"work-item-select-{api.First.Id:N}").Text.Should().Contain(api.First.Title);
        renderer.Find("work-items-previous").Attribute("disabled").Should().Be(true);
        renderer.Find("editor-title").Attribute("value").Should().Be("keep draft on a different list page");
        requests.Should().Equal(new ProjectWorkItemListRequest(api.First.ProjectId, Limit: 101, Offset: 100),
            new ProjectWorkItemListRequest(api.First.ProjectId, Limit: 101));
        api.CountProjects.Should().Equal(api.First.ProjectId);
    }

    [Fact]
    public async Task A_pending_next_page_cannot_replace_results_after_a_filter_change()
    {
        var api = new Api();
        var rows = Enumerable.Range(0, 100).Select(index => api.First with { Id = Guid.NewGuid(), Title = $"Work item {index}" })
            .Prepend(api.First).ToArray();
        var last = rows[^1];
        var pending = new TaskCompletionSource<IReadOnlyList<ProjectWorkItemResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<ProjectWorkItemListRequest>();
        api.ReadList = (request, _) =>
        {
            if (request.ProjectId != api.First.ProjectId) return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>([]);
            requests.Add(request);
            if (request.Offset == 100) return pending.Task;
            return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>(request.Status.HasValue ? [api.First] : rows);
        };
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("work-items-project", api.First.ProjectId);
        requests.Clear();

        var next = renderer.ClickAsync("work-items-next");
        try
        {
            await renderer.FlushAsync();
            await ChangeFilterAsync(renderer, "篩選待辦狀態", ProjectWorkItemStatus.Pending.ToString());
            next.IsCompleted.Should().BeFalse();
        }
        finally
        {
            pending.TrySetResult([last]);
            await next;
        }

        renderer.Find($"work-item-select-{api.First.Id:N}").Text.Should().Contain(api.First.Title);
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), $"work-item-select-{last.Id:N}"));
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), "work-items-next"));
        requests.Should().Equal(new ProjectWorkItemListRequest(api.First.ProjectId, Limit: 101, Offset: 100),
            new ProjectWorkItemListRequest(api.First.ProjectId, Status: ProjectWorkItemStatus.Pending, Limit: 101));
    }

    [Fact]
    public async Task Submitted_search_finds_work_outside_the_current_page_and_ignores_a_late_search_response()
    {
        var api = new Api();
        var hit = api.First with { Id = Guid.NewGuid(), Title = "Archived project research" };
        var oldHit = api.First with { Id = Guid.NewGuid(), Title = "Older search response" };
        var rows = Enumerable.Range(0, 100).Select(index => api.First with { Id = Guid.NewGuid(), Title = $"Work item {index}" })
            .Prepend(api.First).Append(hit).ToArray();
        var pending = new TaskCompletionSource<IReadOnlyList<ProjectWorkItemResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<ProjectWorkItemListRequest>();
        api.ReadList = (request, _) =>
        {
            if (request.ProjectId != api.First.ProjectId) return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>([]);
            requests.Add(request);
            if (request.Query == "older") return pending.Task;
            var matching = request.Query == "research" ? [hit] : rows;
            return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>(matching.Skip(request.Offset).Take(request.Limit).ToArray());
        };
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("work-items-project", api.First.ProjectId);
        await renderer.ChangeAsync("editor-title", "original draft");
        await renderer.ClickAsync("work-items-next");
        requests.Clear();

        await EnterAsync("older");
        requests.Should().BeEmpty();
        var previousSearch = SubmitAsync();
        try
        {
            await renderer.FlushAsync();
            await EnterAsync("  research  ");
            await SubmitAsync();
            previousSearch.IsCompleted.Should().BeFalse();
        }
        finally
        {
            pending.TrySetResult([oldHit]);
            await previousSearch;
        }

        renderer.Find($"work-item-select-{hit.Id:N}").Text.Should().Contain(hit.Title);
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), $"work-item-select-{oldHit.Id:N}"));
        renderer.Find("editor-title").Attribute("value").Should().Be("original draft");
        renderer.Find("editor-original-revision").Text.Should().Contain("7");
        requests.Should().Equal(new ProjectWorkItemListRequest(api.First.ProjectId, Limit: 101) { Query = "older" },
            new ProjectWorkItemListRequest(api.First.ProjectId, Limit: 101) { Query = "research" });

        Task EnterAsync(string text) => renderer.DispatchAsync(renderer.Elements().Single(element =>
            Equals(element.Attribute("id"), "work-items-search-input")), "oninput", new ChangeEventArgs { Value = text });
        Task SubmitAsync() => renderer.DispatchAsync(renderer.Elements().Single(element =>
            element.Tag == "form" && Equals(element.Attribute("role"), "search")), "onsubmit", EventArgs.Empty);
    }

    [Fact]
    public async Task A_late_maturity_filter_reply_cannot_replace_new_results_or_clear_the_same_project_draft()
    {
        var api = new Api();
        var outdated = api.First with { Id = Guid.NewGuid(), Title = "old maturity response", DefinitionState = ProjectWorkItemDefinitionState.Draft };
        var current = api.First with { Id = Guid.NewGuid(), Title = "current maturity response", DefinitionState = ProjectWorkItemDefinitionState.Frozen };
        var delayed = new TaskCompletionSource<IReadOnlyList<ProjectWorkItemResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.ReadList = (request, _) => request.ProjectId != api.First.ProjectId ? Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>([])
            : request.DefinitionState switch
            {
                ProjectWorkItemDefinitionState.Draft => delayed.Task,
                ProjectWorkItemDefinitionState.Frozen => Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>([current]),
                _ => Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>([api.First])
            };
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("work-items-project", api.First.ProjectId);
        await renderer.ChangeAsync("editor-title", "draft kept across maturity filters");

        var oldFilter = ChangeFilterAsync(renderer, "篩選成熟度", ProjectWorkItemDefinitionState.Draft.ToString());
        try
        {
            await renderer.FlushAsync();
            await ChangeFilterAsync(renderer, "篩選成熟度", ProjectWorkItemDefinitionState.Frozen.ToString());
            renderer.Find($"work-item-select-{current.Id:N}").Text.Should().Contain(current.Title);
            oldFilter.IsCompleted.Should().BeFalse();
        }
        finally
        {
            delayed.TrySetResult([outdated]);
            await oldFilter;
        }

        renderer.Find($"work-item-select-{current.Id:N}").Text.Should().Contain(current.Title);
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), $"work-item-select-{outdated.Id:N}"));
        renderer.Find("editor-title").Attribute("value").Should().Be("draft kept across maturity filters");
        renderer.Elements().Should().Contain(element => element.Text.Contains("不代表已失去存取權"));
        api.CountProjects.Should().Equal(api.First.ProjectId);
    }

    private static Task ChangeFilterAsync(WorkItemEditorTestRenderer renderer, string label, string value) => renderer.DispatchAsync(
        Filter(renderer, label), "onchange", new ChangeEventArgs { Value = value });

    private static WorkItemEditorElement Filter(WorkItemEditorTestRenderer renderer, string label)
        => renderer.Elements().Single(element => element.Tag == "select" && Equals(element.Attribute("aria-label"), label));

    [Fact]
    public async Task Sign_out_clears_private_list_and_editor_without_another_api_read()
    {
        var api = new Api(); using var services = Services(api);
        await using var renderer = Renderer(services); await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("editor-title", "private-unsaved"); var reads = api.Reads;
        await renderer.UpdateAsync(Parameters(Task.FromResult(new AuthenticationState(new(new ClaimsIdentity())))));
        renderer.Elements().Should().NotContain(element => element.Text.Contains("private-unsaved") || element.Text.Contains(api.First.Title));
        renderer.Elements().Should().NotContain(element => element.Attributes.ContainsKey("data-testid") && Equals(element.Attributes["data-testid"], "editor-title"));
        api.Reads.Should().Be(reads); api.Command.Should().BeNull();
    }

    [Fact]
    public async Task Old_page_composer_events_cannot_refill_or_submit_after_identity_changes()
    {
        var api = new Api(); using var services = Services(api);
        await using var renderer = Renderer(services); await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ClickAsync("work-items-compose"); await renderer.ChangeAsync("work-items-create-title", "old private title");
        var oldTitle = renderer.Find("work-items-create-title"); var oldSubmit = renderer.Find("work-items-create-submit");
        await renderer.UpdateAsync(Parameters(Auth()));
        await renderer.ClickAsync("work-items-compose"); await renderer.ChangeAsync("work-items-create-title", "new subject title");
        var changeError = await Record.ExceptionAsync(() => renderer.DispatchAsync(oldTitle, "onchange", new ChangeEventArgs { Value = "late old private title" }));
        if (changeError is not null) changeError.Should().BeOfType<ArgumentException>();
        renderer.Find("work-items-create-title").Attribute("value").Should().Be("new subject title");
        var submitError = await Record.ExceptionAsync(() => renderer.DispatchAsync(oldSubmit, "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));
        if (submitError is not null) submitError.Should().BeOfType<ArgumentException>();
        api.LegacyWrites.Should().Be(0); api.Command.Should().BeNull(); api.Creates.Should().BeEmpty();
    }

    [Fact]
    public async Task Exact_old_receipt_does_not_replace_a_newer_version_already_read_into_the_list()
    {
        var api = new Api { ApplyFailure = new HttpRequestException("synthetic transport") }; using var services = Services(api);
        await using var renderer = Renderer(services); await renderer.MountAsync<PageHost>(Parameters(Auth()));
        await renderer.ChangeAsync("editor-title", "original-edit"); await renderer.ClickAsync("editor-save");
        api.ListRevision = 99; await renderer.ClickAsync("work-items-refresh");
        api.RecoveryReceipt = api.Receipt(api.Command!); await renderer.ClickAsync("editor-recover");
        renderer.Find($"work-item-select-{api.First.Id:N}").Text.Should().Contain("newer-list-title").And.NotContain("original-edit");
        api.Recoveries.Should().Be(1);
    }

    [Fact]
    public async Task A_delayed_list_cannot_replace_a_newer_edit_receipt()
    {
        var api = new Api();
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));

        var delayed = new TaskCompletionSource<IReadOnlyList<ProjectWorkItemResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.PendingFirstList = delayed;
        var refresh = renderer.ClickAsync("work-items-refresh");
        await renderer.FlushAsync();
        try
        {
            await renderer.ChangeAsync("editor-title", "saved-during-refresh");
            await renderer.ClickAsync("editor-save");
            renderer.Find($"work-item-select-{api.First.Id:N}").Text.Should().Contain("saved-during-refresh");
        }
        finally
        {
            delayed.TrySetResult([api.First]);
            await refresh;
        }

        renderer.Find($"work-item-select-{api.First.Id:N}").Text.Should().Contain("saved-during-refresh");
        renderer.Find("editor-title").Attribute("value").Should().Be("saved-during-refresh");
    }

    [Fact]
    public async Task A_delayed_active_list_cannot_resurrect_an_archived_item_or_drop_its_detail()
    {
        var api = new Api();
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));

        var delayed = new TaskCompletionSource<IReadOnlyList<ProjectWorkItemResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.PendingFirstList = delayed;
        var refresh = renderer.ClickAsync("work-items-refresh");
        await renderer.FlushAsync();
        var rowId = $"work-item-select-{api.First.Id:N}";
        try
        {
            await renderer.ClickAsync("editor-archive");
            api.Command!.Operation.Should().Be(WorkItemEditOperation.Archive);
            renderer.Find("editor-restore").Should().NotBeNull();
            renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), rowId));
        }
        finally
        {
            delayed.TrySetResult([api.First]);
            await refresh;
        }

        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), rowId));
        renderer.Elements().Should().Contain(element => element.Text.Contains("目前選取未出現在本頁清單"));
        renderer.Find("editor-restore").Should().NotBeNull();
    }

    [Fact]
    public async Task A_delayed_refresh_keeps_the_item_selected_while_the_list_was_loading()
    {
        var api = new Api();
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));

        var delayed = new TaskCompletionSource<IReadOnlyList<ProjectWorkItemResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.PendingFirstList = delayed;
        var refresh = renderer.ClickAsync("work-items-refresh");
        await renderer.FlushAsync();
        try
        {
            await renderer.ClickAsync($"work-item-select-{api.Second.Id:N}");
            await renderer.ChangeAsync("editor-title", "new-selection-draft");
        }
        finally
        {
            delayed.TrySetResult([api.First]);
            await refresh;
        }

        renderer.Find("editor-title").Attribute("value").Should().Be("new-selection-draft");
        await renderer.ClickAsync("editor-save");
        api.Command!.WorkItemId.Should().Be(api.Second.Id);
        api.Command.Patch.Title.Should().Be("new-selection-draft");
    }

    [Fact]
    public async Task Project_count_distinguishes_loading_unavailable_and_zero_without_interfering_with_the_list()
    {
        var pending = new TaskCompletionSource<ProjectWorkItemCounts?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Api { ReadCounts = (_, _) => pending.Task };
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        api.CountProjects.Should().BeEmpty();
        var selection = renderer.ChangeAsync("work-items-project", "ContextHub");
        await renderer.FlushAsync();

        var status = renderer.Find("work-items-project-counts");
        status.Attribute("role").Should().Be("status");
        status.Text.Should().Contain("正在載入");
        renderer.Find($"work-item-select-{api.First.Id:N}").Text.Should().Contain(api.First.Title);

        pending.SetException(new HttpRequestException("Synthetic count unavailability."));
        await selection;
        renderer.Find("work-items-project-counts").Text.Should().Contain("暫無").And.NotContain("0");
        renderer.Find($"work-item-select-{api.First.Id:N}").Text.Should().Contain(api.First.Title);

        api.ReadCounts = (_, _) => Task.FromResult<ProjectWorkItemCounts?>(new(0, 0));
        await renderer.ClickAsync("work-items-refresh");
        renderer.Find("work-items-project-counts").Text.Should().Contain("已完成 0 項／納入統計 0 項");
        await renderer.ChangeAsync("work-items-project", string.Empty);
        renderer.Find("work-items-project-counts").Text.Should().BeEmpty();
        api.CountProjects.Should().Equal("ContextHub", "ContextHub");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_project_count_cannot_replace_a_newer_selection_or_refresh(bool switchProject)
    {
        var old = new TaskCompletionSource<ProjectWorkItemCounts?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        var api = new Api
        {
            ReadCounts = (_, token) =>
            {
                oldToken = token;
                return old.Task;
            }
        };
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        var selecting = renderer.ChangeAsync("work-items-project", "ContextHub");
        await renderer.FlushAsync();
        api.ReadCounts = (_, _) => Task.FromResult<ProjectWorkItemCounts?>(new(2, 3));
        if (switchProject)
        {
            await renderer.ChangeAsync("work-items-project", "Other");
        }
        else
        {
            await renderer.ClickAsync("work-items-refresh");
        }

        old.SetResult(new(14, 15));
        await selecting;
        oldToken.IsCancellationRequested.Should().BeTrue();
        renderer.Find("work-items-project-counts").Text.Should().Contain("已完成 2 項／納入統計 3 項").And.NotContain("14");
        api.CountProjects.Should().Equal("ContextHub", switchProject ? "Other" : "ContextHub");
    }

    [Fact]
    public async Task Completing_a_work_item_refreshes_the_authoritative_count_instead_of_applying_a_local_delta()
    {
        var old = new TaskCompletionSource<ProjectWorkItemCounts?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Api();
        api.ReadCounts = (_, _) => api.Command?.Patch.Status == ProjectWorkItemStatus.Completed
            ? Task.FromResult<ProjectWorkItemCounts?>(new(7, 10))
            : old.Task;
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        var selecting = renderer.ChangeAsync("work-items-project", "ContextHub");
        await renderer.FlushAsync();

        await renderer.ClickAsync("editor-complete");
        old.SetResult(new(2, 3));
        await selecting;
        api.Command!.Patch.Status.Should().Be(ProjectWorkItemStatus.Completed);
        renderer.Find("work-items-project-counts").Text.Should().Contain("已完成 7 項／納入統計 10 項");
        api.CountProjects.Should().Equal("ContextHub", "ContextHub");
    }

    [Fact]
    public async Task Signing_out_discards_a_pending_project_count()
    {
        var pending = new TaskCompletionSource<ProjectWorkItemCounts?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Api { ReadCounts = (_, _) => pending.Task };
        using var services = Services(api);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<PageHost>(Parameters(Auth()));
        var selecting = renderer.ChangeAsync("work-items-project", "ContextHub");
        await renderer.FlushAsync();
        await renderer.UpdateAsync(Parameters(Task.FromResult(new AuthenticationState(new(new ClaimsIdentity())))));

        pending.SetResult(new(14, 15));
        await selecting;
        renderer.Find("work-items-project-counts").Text.Should().BeEmpty();
        api.CountProjects.Should().Equal("ContextHub");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"information":{"projectId":"Team/One"},"workItemCounts":{"completed":0,"eligible":0}}""", 0L, 0L)]
    [InlineData(HttpStatusCode.OK, """{"information":{"projectId":"Team/One"},"workItemCounts":{"completed":2,"eligible":3}}""", 2L, 3L)]
    [InlineData(HttpStatusCode.OK, """{"projectId":"Team/One"}""", null, null)]
    [InlineData(HttpStatusCode.OK, """{"information":{"projectId":"Team/One"},"workItemCounts":{"completed":0}}""", null, null)]
    [InlineData(HttpStatusCode.OK, """{"information":{"projectId":"Team/Other"},"workItemCounts":{"completed":0,"eligible":0}}""", null, null)]
    [InlineData(HttpStatusCode.OK, """{"information":{"projectId":"Team/One"},"workItemCounts":{"completed":3,"eligible":2}}""", null, null)]
    [InlineData(HttpStatusCode.NotFound, "", null, null)]
    public async Task Typed_client_reads_only_the_matching_opt_in_projection(HttpStatusCode status, string payload, long? completed, long? eligible)
    {
        using var handler = new CountsHandler(status, payload);
        using var http = new HttpClient(handler) { BaseAddress = new("https://context-hub.example.test/") };
        var result = await new ContextHubApiClient(http).GetProjectWorkItemCountsAsync("Team/One", CancellationToken.None);

        handler.PathAndQuery.Should().Be("/api/projects/information/Team%2FOne?includeWorkItemCounts=true");
        if (completed is long count && eligible is long total)
        {
            result.Should().Be(new ProjectWorkItemCounts(count, total));
        }
        else
        {
            result.Should().BeNull();
        }
    }

    [Fact]
    public async Task Account_bound_count_passes_the_complete_project_identifier_as_a_query_parameter()
    {
        var account = DashboardExportAccount.Require((await Auth()).User);
        using var handler = new CountsHandler(HttpStatusCode.OK,
            """{"information":{"projectId":"Team/One"},"workItemCounts":{"completed":2,"eligible":3}}""");
        using var http = new HttpClient(handler) { BaseAddress = new("https://context-hub.example.test/") };
        var result = await new ContextHubApiClient(http).GetProjectWorkItemCountsAsync("Team/One", account, CancellationToken.None);

        handler.PathAndQuery.Should().Be("/api/work-items/counts?projectId=Team%2FOne");
        result.Should().Be(new ProjectWorkItemCounts(2, 3));
    }

    private sealed class CountsHandler(HttpStatusCode status, string payload) : HttpMessageHandler
    {
        public string? PathAndQuery { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Method.Should().Be(HttpMethod.Get);
            PathAndQuery = request.RequestUri?.PathAndQuery;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }

    private static ServiceProvider Services(Api api) => new ServiceCollection().AddLogging().AddSingleton(api.Client)
        .AddScoped<WorkItemEditRecoveryJournal>()
        .AddScoped<IWorkItemEditBrowserRecoveryStore, TestWorkItemEditBrowserRecoveryStore>()
        .AddSingleton<NavigationManager>(new TestNavigationManager())
        .AddSingleton<IJSRuntime, WorkItemFocusJavaScript>()
        .BuildServiceProvider();

    private sealed class WorkItemFocusJavaScript : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => identifier is "contextHubShell.focusCurrentItem" or "Blazor._internal.domWrapper.focus"
                ? ValueTask.FromResult(default(TValue)!)
                : ValueTask.FromException<TValue>(new InvalidOperationException($"Unexpected JavaScript call: {identifier}"));
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/project-work-items");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private static WorkItemEditorTestRenderer Renderer(ServiceProvider services) => new(services, services.GetRequiredService<ILoggerFactory>());
    private static ParameterView Parameters(Task<AuthenticationState> auth) => ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(PageHost.Authentication)] = auth });
    private static Task<AuthenticationState> Auth() => Task.FromResult(new AuthenticationState(new(new ClaimsIdentity(
        [new("contexthub:tenant_id", Guid.NewGuid().ToString()), new("contexthub:user_id", Guid.NewGuid().ToString()), new(ClaimTypes.Name, "synthetic")], "synthetic-cookie"))));
    public sealed class PageHost : ComponentBase
    {
        [Parameter] public Task<AuthenticationState> Authentication { get; set; } = null!;
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<CascadingValue<Task<AuthenticationState>>>(0); builder.AddAttribute(1, "Value", Authentication);
            builder.AddAttribute(2, "ChildContent", (RenderFragment)(child => { child.OpenComponent<ProjectWorkItems>(0); child.CloseComponent(); })); builder.CloseComponent();
        }
    }
    private sealed class Api
    {
        public ProjectWorkItemResult First { get; } = Row(Guid.NewGuid(), "ContextHub", "private-first-title");
        public ProjectWorkItemResult Second { get; } = Row(Guid.NewGuid(), "Other", "other-title");
        public long ListRevision { get; set; } = 7;
        public bool OmitFirstFromLists { get; set; }
        public int Reads { get; private set; }
        public int DetailReads { get; private set; }
        public int LegacyWrites { get; private set; }
        public int Recoveries { get; private set; }
        public List<DashboardExportAccount> EditAccounts { get; } = [];
        public List<(string Operation, DashboardExportAccount Account)> PageAccounts { get; } = [];
        public List<ProjectWorkItemCreateRequest> Creates { get; } = [];
        public string? CreateReceiptProject { get; init; }
        public WorkItemEditCommand? Command { get; private set; }
        public Exception? ApplyFailure { get; set; }
        public WorkItemEditReceipt? RecoveryReceipt { get; set; }
        public TaskCompletionSource<IReadOnlyList<ProjectWorkItemResult>>? PendingFirstList { get; set; }
        public Func<ProjectWorkItemListRequest, CancellationToken, Task<IReadOnlyList<ProjectWorkItemResult>>>? ReadList { get; set; }
        public Func<string, CancellationToken, Task<ProjectWorkItemCounts?>> ReadCounts { get; set; }
            = (_, _) => Task.FromResult<ProjectWorkItemCounts?>(null);
        public List<string> CountProjects { get; } = [];
        public IContextHubApiClient Client { get; }
        public Api() { Client = DispatchProxy.Create<IContextHubApiClient, Proxy>(); ((Proxy)(object)Client).InvokeCall = Invoke; }
        public WorkItemEditReceipt Receipt(WorkItemEditCommand command)
        {
            var current = command.WorkItemId == First.Id ? First : Second;
            var result = current with
            {
                Title = command.Patch.Title ?? current.Title,
                Status = command.Patch.Status ?? current.Status,
                ArchivedAt = command.Operation == WorkItemEditOperation.Archive ? DateTimeOffset.UnixEpoch.AddMinutes(1) : current.ArchivedAt,
                Revision = command.ExpectedRevision!.Value + 1
            };
            return new(Guid.NewGuid(), Guid.NewGuid(), command.ProjectId, command.WorkItemId, command.RequestId, WorkItemEditContract.Hash(command),
                WorkItemEditContract.IntentHashVersion, command.Operation, command.ExpectedRevision.Value, result.Revision!.Value, true, DateTimeOffset.UnixEpoch, result);
        }
        private object Invoke(string name, object?[] args)
        {
            if (name == nameof(IContextHubApiClient.GetProjectInformationProjectsAsync))
            {
                PageAccounts.Add(("catalog", (DashboardExportAccount)args[1]!));
                Reads++; return Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([new(new(Guid.NewGuid(), "ContextHub", "ContextHub", "", DateTimeOffset.UnixEpoch), 1), new(new(Guid.NewGuid(), "Other", "Other", "", DateTimeOffset.UnixEpoch), 1)]);
            }
            if (name == nameof(IContextHubApiClient.GetProjectWorkItemCountsAsync))
            {
                var projectId = (string)args[0]!;
                PageAccounts.Add(("counts", (DashboardExportAccount)args[1]!));
                CountProjects.Add(projectId);
                return ReadCounts(projectId, (CancellationToken)args[^1]!);
            }
            if (name == nameof(IContextHubApiClient.GetProjectWorkItemsAsync))
            {
                Reads++; var request = (ProjectWorkItemListRequest)args[0]!;
                PageAccounts.Add(("list", (DashboardExportAccount)args[1]!));
                if (ReadList is { } readList) return readList(request, (CancellationToken)args[^1]!);
                var row = request.ProjectId == "ContextHub" ? First : Second;
                if (row.Id == First.Id && PendingFirstList is { } pending) return pending.Task;
                if (OmitFirstFromLists && row.Id == First.Id) return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>([]);
                return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>([row with { Revision = ListRevision, Title = ListRevision > 7 ? "newer-list-title" : row.Title }]);
            }
            if (name == nameof(IContextHubApiClient.CreateProjectWorkItemAsync))
            {
                var request = (ProjectWorkItemCreateRequest)args[0]!;
                PageAccounts.Add(("create", (DashboardExportAccount)args[1]!));
                Creates.Add(request);
                return Task.FromResult(Row(Guid.NewGuid(), CreateReceiptProject ?? request.ProjectId, request.Title));
            }
            if (name == nameof(IWorkItemEditingApi.GetWorkItemForEditAsync))
            {
                EditAccounts.Add((DashboardExportAccount)args[2]!);
                Reads++; DetailReads++; return Task.FromResult<ProjectWorkItemResult?>((Guid)args[1]! == First.Id ? First : Second);
            }
            if (name == nameof(IWorkItemEditingApi.ApplyWorkItemEditAsync))
            {
                EditAccounts.Add((DashboardExportAccount)args[1]!);
                Command = (WorkItemEditCommand)args[0]!;
                return ApplyFailure is null ? Task.FromResult(Receipt(Command)) : Task.FromException<WorkItemEditReceipt>(ApplyFailure);
            }
            if (name == nameof(IWorkItemEditingApi.RecoverWorkItemEditAsync))
            {
                EditAccounts.Add((DashboardExportAccount)args[1]!);
                Recoveries++; return Task.FromResult(RecoveryReceipt);
            }
            LegacyWrites++; throw new NotSupportedException("Unexpected legacy or unrelated API path.");
        }
        private static ProjectWorkItemResult Row(Guid id, string project, string title) => new(id, project, title, "description", [], [], ProjectWorkItemStatus.Pending,
            0, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null)
        { Revision = 7 };
    }
    public class Proxy : DispatchProxy
    {
        public Func<string, object?[], object> InvokeCall { get; set; } = null!;
        protected override object Invoke(MethodInfo? targetMethod, object?[]? args) => InvokeCall(targetMethod!.Name, args!);
    }
}
