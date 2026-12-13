using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.DashboardTests;

public sealed class EvaluationResultScopeTests
{
    [Fact]
    public async Task Recorded_profile_comes_from_the_run_response()
    {
        var suite = Suite("Profile label");
        var result = Result(suite) with { EmbeddingProfile = "SERVER-RECORDED-PROFILE" };
        using var services = Services([suite], _ => Task.FromResult(result));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await ChangeFieldAsync(renderer, "例如 compact", "CLIENT-DRAFT-PROFILE");
        await ClickAsync(renderer, "button", "執行目前評測組");
        renderer.Elements().Should().Contain(element => element.Tag == "dd" && element.Text == "SERVER-RECORDED-PROFILE");
        renderer.Elements().Should().NotContain(element => element.Tag == "dd" && element.Text == "CLIENT-DRAFT-PROFILE");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Catalog_denial_invalidates_cached_and_late_runs_even_after_access_returns(HttpStatusCode status)
    {
        var suite = Suite("Authorized suite");
        var pending = new TaskCompletionSource<EvaluationRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var denied = false;
        using var services = Services([suite], _ => ++attempts == 1 ? Task.FromResult(Result(suite)) : pending.Task,
            _ => denied
                ? Task.FromException<IReadOnlyList<EvaluationSuiteResult>>(new HttpRequestException("Synthetic denial", null, status))
                : Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>([suite]));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await ClickAsync(renderer, "button", "執行目前評測組");
        DisplayedResult(renderer).Should().Be("已完成");

        var lateRun = ClickAsync(renderer, "button", "執行目前評測組");
        try
        {
            await renderer.FlushAsync();
            denied = true;
            await ClickAsync(renderer, "button", "重新整理");
            renderer.Elements().Should().NotContain(element => element.Tag == "article" && element.Text.Contains(suite.Name));
            DisplayedResult(renderer).Should().Be("未執行");

            denied = false;
            await ClickAsync(renderer, "button", "重新整理");
            DisplayedResult(renderer).Should().Be("未執行");
            renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "執行目前評測組").Disabled.Should().BeTrue();
            pending.SetResult(Result(suite));
            await lateRun;
            DisplayedResult(renderer).Should().Be("未執行");
            renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "執行目前評測組").Disabled.Should().BeFalse();
        }
        finally
        {
            pending.TrySetCanceled();
            await lateRun;
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Catalog_transport_keeps_the_authoritative_denial_status(HttpStatusCode status)
    {
        using var handler = new CatalogStatusHandler(status);
        using var http = new HttpClient(handler) { BaseAddress = new("https://evaluation.example.test") };
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new ContextHubApiClient(http).GetEvaluationSuitesAsync("FixtureProject", CancellationToken.None));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task A_catalog_denial_discards_cached_results_from_other_projects()
    {
        var first = Suite("First suite");
        var other = Suite("Restricted suite", "other");
        using var services = Services([first], _ => Task.FromResult(Result(first)), project => project == other.ProjectId
            ? Task.FromException<IReadOnlyList<EvaluationSuiteResult>>(new HttpRequestException(null, null, HttpStatusCode.Forbidden))
            : Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>([first]));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await ClickAsync(renderer, "button", "執行目前評測組");
        DisplayedResult(renderer).Should().Be("已完成");

        await ChangeProjectAsync(renderer, other.ProjectId);
        await ClickAsync(renderer, "button", "重新整理");
        await ChangeProjectAsync(renderer, first.ProjectId);
        await ClickAsync(renderer, "button", "重新整理");
        renderer.Elements().Should().Contain(element => element.Tag == "article" && element.Text.Contains(first.Name));
        DisplayedResult(renderer).Should().Be("未執行");
    }

    [Fact]
    public async Task A_catalog_failure_before_any_snapshot_does_not_report_an_empty_catalog()
    {
        using var services = Services([], _ => throw new InvalidOperationException("No run was requested"),
            _ => Task.FromException<IReadOnlyList<EvaluationSuiteResult>>(new HttpRequestException(null, null, HttpStatusCode.ServiceUnavailable)));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        var elements = renderer.Elements();
        elements.Should().Contain(element => Equals(element.Attribute("role"), "alert") && element.Text.Contains("503"));
        elements.Should().NotContain(element => element.Text.Contains("尚未建立評測集"));
        elements.Where(element => Equals(element.Attribute("class"), "metric-value-inline")).Take(2)
            .Select(element => element.Text.Trim()).Should().Equal("—", "—");
    }

    private sealed class CatalogStatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/evaluation/suites?projectId=FixtureProject", request.RequestUri!.PathAndQuery);
            return Task.FromResult(++Calls == 1
                ? new HttpResponseMessage(status)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<EvaluationSuiteResult>()) });
        }
    }

    [Fact]
    public async Task Changing_the_refreshed_project_clears_the_old_snapshot_while_waiting_and_after_failure()
    {
        var first = Suite("First project suite");
        var pending = new TaskCompletionSource<IReadOnlyList<EvaluationSuiteResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = Services([first], _ => Task.FromResult(Result(first)), project =>
            project == "other" ? pending.Task : Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>([first]));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await ClickAsync(renderer, "button", "執行目前評測組");
        DisplayedResult(renderer).Should().Be("已完成");

        await ChangeProjectAsync(renderer, "other");
        var refresh = ClickAsync(renderer, "button", "重新整理");
        try
        {
            await renderer.FlushAsync();
            AssertNoOldSnapshot();
            pending.SetException(new HttpRequestException("Fixture project load unavailable"));
            await refresh;
            AssertNoOldSnapshot();
        }
        finally
        {
            pending.TrySetCanceled();
            await refresh;
        }

        void AssertNoOldSnapshot()
        {
            renderer.Elements().Should().NotContain(element => element.Tag == "article" && element.Text.Contains(first.Name));
            renderer.Elements().Should().NotContain(element => element.Tag == "button" && element.Text.Trim() == "執行目前評測組");
            DisplayedResult(renderer).Should().Be("未執行");
        }
    }

    [Fact]
    public async Task A_failed_refresh_for_the_same_project_keeps_its_last_result_and_suite()
    {
        var first = Suite("First project suite");
        var fail = false;
        using var services = Services([first], _ => Task.FromResult(Result(first)), _ => fail
            ? Task.FromException<IReadOnlyList<EvaluationSuiteResult>>(new HttpRequestException("Fixture project load unavailable"))
            : Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>([first]));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await ClickAsync(renderer, "button", "執行目前評測組");

        fail = true;
        await ClickAsync(renderer, "button", "重新整理");
        renderer.Elements().Should().Contain(element => element.Tag == "article" && element.Text.Contains(first.Name));
        DisplayedResult(renderer).Should().Be("已完成");
    }

    [Fact]
    public async Task Finishing_a_run_refreshes_its_submitted_project_even_if_the_create_draft_changed()
    {
        var first = Suite("First project suite");
        var requests = new List<string>();
        var pending = new TaskCompletionSource<EvaluationRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = Services([first], _ => pending.Task, project =>
        {
            requests.Add(project);
            return Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>([first]);
        });
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        var run = ClickAsync(renderer, "button", "執行目前評測組");
        try
        {
            await renderer.FlushAsync();
            await ChangeProjectAsync(renderer, "other");
            pending.SetResult(Result(first));
            await run;
            requests.Should().Equal(first.ProjectId, first.ProjectId);
            DisplayedResult(renderer).Should().Be("已完成");
        }
        finally
        {
            pending.TrySetCanceled();
            await run;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Returning_to_the_initial_project_ignores_the_superseded_project_refresh(bool fail)
    {
        var first = Suite("First project suite");
        var current = Suite("Current project suite");
        var other = Suite("Other project suite", "other");
        var pending = new TaskCompletionSource<IReadOnlyList<EvaluationSuiteResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<string>();
        using var services = Services([first], _ => throw new InvalidOperationException("No run was requested"), project =>
        {
            requests.Add(project);
            return project == other.ProjectId ? pending.Task :
                Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>(requests.Count == 1 ? [first] : [current]);
        });
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        var refreshButton = renderer.Elements().Single(item => item.Tag == "button" && item.Text.Trim() == "重新整理");
        await ChangeProjectAsync(renderer, other.ProjectId);
        var oldRefresh = renderer.DispatchAsync(refreshButton, "onclick", new MouseEventArgs());
        try
        {
            await renderer.FlushAsync();
            await ChangeProjectAsync(renderer, first.ProjectId);
            await renderer.DispatchAsync(refreshButton, "onclick", new MouseEventArgs());

            if (fail)
                pending.SetException(new HttpRequestException("Superseded project error"));
            else
                pending.SetResult([other]);

            await oldRefresh;
            requests.Should().Equal(first.ProjectId, other.ProjectId, first.ProjectId);
            renderer.Elements().Should().Contain(element => element.Tag == "article" && element.Text.Contains(current.Name));
            renderer.Elements().Should().NotContain(element => element.Tag == "article" && element.Text.Contains(other.Name));
            renderer.Elements().Should().NotContain(element => Equals(element.Attribute("class"), "inline-error"));
        }
        finally
        {
            pending.TrySetCanceled();
            await oldRefresh;
        }
    }

    [Fact]
    public async Task Creating_a_suite_selects_it_after_loading_the_submitted_project()
    {
        var first = Suite("First project suite");
        var earlier = Suite("Earlier other suite", "other");
        var created = Suite("Created other suite", "other");
        var pendingRun = new TaskCompletionSource<EvaluationRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingCreate = new TaskCompletionSource<EvaluationSuiteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = Services([first], _ => pendingRun.Task, project =>
            Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>(project == created.ProjectId ? [earlier, created] : [first]), request =>
        {
            request.ProjectId.Should().Be(created.ProjectId);
            request.Name.Should().Be(created.Name);
            return pendingCreate.Task;
        });
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();

        var run = ClickAsync(renderer, "button", "執行目前評測組");
        Task submit = Task.CompletedTask;
        try
        {
            await renderer.FlushAsync();
            await FillCreateDraftAsync(renderer, created);
            submit = ClickAsync(renderer, "button", "建立評測集");
            await renderer.FlushAsync();
            pendingRun.SetResult(Result(first));
            await run;
            pendingCreate.SetResult(created);
            await submit;

            renderer.Elements().Should().Contain(element => element.Tag == "article" &&
                Equals(element.Attribute("class"), "stack-item stack-item-selectable stack-item-selected") && element.Text.Contains(created.Name));
            renderer.Elements().Should().NotContain(element => element.Tag == "article" && element.Text.Contains(first.Name));
        }
        finally
        {
            pendingRun.TrySetCanceled();
            pendingCreate.TrySetCanceled();
            await Task.WhenAll(run, submit);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_completed_create_reports_its_result_without_replacing_a_new_draft(bool changeProject)
    {
        var first = Suite("First project suite");
        var created = Suite("Created other suite", "other");
        var pending = new TaskCompletionSource<EvaluationSuiteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = Services([first], _ => throw new InvalidOperationException("No run was requested"), project =>
            Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>(project == created.ProjectId ? [created] : [first]), _ => pending.Task);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await FillCreateDraftAsync(renderer, created);
        var submit = ClickAsync(renderer, "button", "建立評測集");
        try
        {
            await renderer.FlushAsync();
            if (changeProject)
                await ChangeProjectAsync(renderer, "new-draft-project");
            await ChangeFieldAsync(renderer, "例如：基準檢索／重建索引回歸", "New draft suite");
            pending.SetResult(created);
            await submit;

            var message = changeProject ? "已在專案「other」建立評測集" : "評測集已建立";
            var activeSuite = changeProject ? first.Name : created.Name;
            var inactiveSuite = changeProject ? created.Name : first.Name;
            renderer.Elements().Should().Contain(element => (element.Attribute("class") as string ?? "").Split(" ", StringSplitOptions.RemoveEmptyEntries).Contains("toast") &&
                element.Text.Contains(message));
            renderer.Elements().Should().Contain(element => element.Tag == "input" && Equals(element.Attribute("value"), "New draft suite"));
            renderer.Elements().Should().Contain(element => element.Tag == "article" && element.Text.Contains(activeSuite));
            renderer.Elements().Should().NotContain(element => element.Tag == "article" && element.Text.Contains(inactiveSuite));
        }
        finally
        {
            pending.TrySetCanceled();
            await submit;
        }
    }

    [Fact]
    public async Task A_created_suite_remains_in_the_new_projects_list_when_the_readback_fails()
    {
        var existing = Suite("Existing suite");
        var created = Suite("New suite", "other");
        using var services = Services([existing], _ => throw new InvalidOperationException("An evaluation was not requested"),
            project => project == created.ProjectId
                ? Task.FromException<IReadOnlyList<EvaluationSuiteResult>>(new HttpRequestException("Fixture unavailable"))
                : Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>([existing]),
            _ => Task.FromResult(created));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await FillCreateDraftAsync(renderer, created);

        await ClickAsync(renderer, "button", "建立評測集");

        renderer.Elements().Should().Contain(element => element.Tag == "article" && element.Text.Contains(created.Name));
        renderer.Elements().Should().NotContain(element => element.Tag == "article" && element.Text.Contains(existing.Name));
        renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "alert") &&
            element.Text.Contains("保留最後一份可用資料"));
    }

    [Fact]
    public async Task The_same_suite_cannot_be_submitted_again_while_its_run_is_pending()
    {
        var suite = Suite("Evaluation suite");
        var pending = new TaskCompletionSource<EvaluationRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = new List<Guid>();
        using var services = Services([suite], id =>
        {
            submitted.Add(id);
            return pending.Task;
        });
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        var run = ClickAsync(renderer, "button", "執行目前評測組");
        try
        {
            await renderer.FlushAsync();
            var runActions = renderer.Elements().Where(element => element.Tag == "button" &&
                (element.Text.Trim() == "執行" || element.Text.Trim() == "執行目前評測組"));
            runActions.Should().HaveCount(2).And.OnlyContain(action => action.Disabled);
            submitted.Should().Equal(suite.Id);
        }
        finally
        {
            pending.SetResult(Result(suite));
            await run;
        }

        await ClickAsync(renderer, "button", "執行");
        submitted.Should().Equal(suite.Id, suite.Id);
    }

    [Fact]
    public async Task Selecting_another_suite_hides_the_result_until_returning_to_its_suite()
    {
        var first = Suite("First");
        var second = Suite("Second");
        using var services = Services([first, second], _ => Task.FromResult(Result(first)));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await ClickAsync(renderer, "button", "執行目前評測組");
        DisplayedResult(renderer).Should().Be("已完成");
        await ClickAsync(renderer, "article", second.Name);
        DisplayedResult(renderer).Should().Be("未執行");
        await ClickAsync(renderer, "article", first.Name);
        DisplayedResult(renderer).Should().Be("已完成");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_run_cannot_replace_the_newly_selected_suites_result(bool fail)
    {
        var first = Suite("First");
        var second = Suite("Second");
        var pending = new TaskCompletionSource<EvaluationRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = Services([first, second], id =>
            id == first.Id ? pending.Task : Task.FromResult(Result(second) with { Status = EvaluationRunStatus.Failed }));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        var oldRun = ClickAsync(renderer, "button", "執行目前評測組");
        try
        {
            await renderer.FlushAsync();
            await ClickAsync(renderer, "article", second.Name);
            await ClickAsync(renderer, "button", "執行目前評測組");
            DisplayedResult(renderer).Should().Be("失敗");

            if (fail)
            {
                pending.SetException(new InvalidOperationException("Stale evaluation failure"));
            }
            else
            {
                pending.SetResult(Result(first));
            }

            await oldRun;
            DisplayedResult(renderer).Should().Be("失敗");
            renderer.Elements().Should().NotContain(element =>
                Equals(element.Attribute("role"), "alert") && element.Text.Contains("執行評測失敗", StringComparison.Ordinal));

            await ClickAsync(renderer, "article", first.Name);
            DisplayedResult(renderer).Should().Be(fail ? "未執行" : "已完成");
            renderer.Elements().Any(element => Equals(element.Attribute("role"), "alert") &&
                element.Text.Contains("執行評測失敗", StringComparison.Ordinal)).Should().Be(fail);
        }
        finally
        {
            pending.TrySetCanceled();
            await oldRun;
        }
    }

    [Fact]
    public async Task Reused_suite_ids_do_not_share_run_state_across_project_scopes()
    {
        var first = Suite("First project suite");
        var other = first with { Name = "Other project suite", ProjectId = "other" };
        var pending = new TaskCompletionSource<EvaluationRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = Services([first], _ => pending.Task, project =>
            Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>(project == "other" ? [other] : [first]));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        var run = ClickAsync(renderer, "button", "執行目前評測組");
        try
        {
            await renderer.FlushAsync();
            await ChangeProjectAsync(renderer, "other");
            await ClickAsync(renderer, "button", "重新整理");
            renderer.Elements().Should().ContainSingle(element => element.Tag == "button" &&
                element.Text.Trim() == "執行目前評測組" && !element.Disabled);
            DisplayedResult(renderer).Should().Be("未執行");

            pending.SetException(new HttpRequestException("Isolated first project unavailable"));
            await run;
            renderer.Elements().Should().NotContain(element => Equals(element.Attribute("role"), "alert"));

            await ChangeProjectAsync(renderer, first.ProjectId);
            await ClickAsync(renderer, "button", "重新整理");
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "alert") &&
                element.Text.Contains("執行評測失敗", StringComparison.Ordinal));
        }
        finally
        {
            pending.TrySetCanceled();
            await run;
        }
    }

    [Fact]
    public async Task Unexpected_response_cannot_replace_the_current_suites_last_result()
    {
        var suite = Suite("First");
        var returned = Result(suite);
        using var services = Services([suite], _ => Task.FromResult(returned));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await ClickAsync(renderer, "button", "執行目前評測組");
        DisplayedResult(renderer).Should().Be("已完成");

        returned = returned with { SuiteId = Guid.NewGuid(), Status = EvaluationRunStatus.Failed };
        await ClickAsync(renderer, "button", "執行目前評測組");
        DisplayedResult(renderer).Should().Be("已完成");
        renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "alert") &&
            element.Text.Contains("評測回應與請求的評測組或專案不符", StringComparison.Ordinal));
    }

    private static EvaluationSuiteResult Suite(string name, string project = ProjectContext.DefaultProjectId)
        => new(Guid.NewGuid(), project, name, "", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, []);

    private static EvaluationRunResult Result(EvaluationSuiteResult suite)
        => new(Guid.NewGuid(), suite.Id, suite.ProjectId, EvaluationRunStatus.Completed, "compact", MemoryQueryMode.CurrentOnly,
            false, 5, 1m, 1m, 1m, 10d, "", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, []);

    private static string DisplayedResult(WorkItemEditorTestRenderer renderer)
        => renderer.Elements().Where(element => Equals(element.Attribute("class"), "metric-value-inline")).ElementAt(2).Text.Trim();

    private static Task ClickAsync(WorkItemEditorTestRenderer renderer, string tag, string text)
    {
        var element = renderer.Elements().Single(item => item.Tag == tag && item.Events.ContainsKey("onclick") &&
            (tag == "button" ? item.Text.Trim() == text : item.Text.Contains(text, StringComparison.Ordinal)));
        return renderer.DispatchAsync(element, "onclick", new MouseEventArgs());
    }

    private static Task ChangeProjectAsync(WorkItemEditorTestRenderer renderer, string project)
        => ChangeFieldAsync(renderer, "ContextHub", project);

    private static async Task FillCreateDraftAsync(WorkItemEditorTestRenderer renderer, EvaluationSuiteResult suite)
    {
        await ChangeProjectAsync(renderer, suite.ProjectId);
        await ChangeFieldAsync(renderer, "例如：基準檢索／重建索引回歸", suite.Name);
        await ChangeFieldAsync(renderer, "例如：儲存庫說明／合併請求摘要", "Fixture scenario");
        await ChangeFieldAsync(renderer, "請填使用者真的會查的問題", "Fixture query");
        await ChangeFieldAsync(renderer, "demo-memory", "fixture-key");
    }

    private static Task ChangeFieldAsync(WorkItemEditorTestRenderer renderer, string placeholder, string value)
    {
        var input = renderer.Elements().Single(item => item.Attribute("placeholder") is string text && text.StartsWith(placeholder, StringComparison.Ordinal));
        return renderer.DispatchAsync(input, "onchange", new ChangeEventArgs { Value = value });
    }

    private static ServiceProvider Services(IReadOnlyList<EvaluationSuiteResult> suites, Func<Guid, Task<EvaluationRunResult>> run,
        Func<string, Task<IReadOnlyList<EvaluationSuiteResult>>>? load = null,
        Func<EvaluationSuiteCreateRequest, Task<EvaluationSuiteResult>>? create = null)
    {
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (name, args) => name switch
        {
            nameof(IContextHubApiClient.GetEvaluationSuitesAsync) => load?.Invoke((string)args[0]!) ?? Task.FromResult(suites),
            nameof(IContextHubApiClient.CreateEvaluationSuiteAsync) when create is not null => create((EvaluationSuiteCreateRequest)args[0]!),
            nameof(IContextHubApiClient.RunEvaluationAsync) => run(((EvaluationRunRequest)args[0]!).SuiteId),
            _ => throw new InvalidOperationException($"Unexpected evaluation client method {name}.")
        };
        return new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<NavigationManager>(new TestNavigationManager())
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/evaluation");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }
}
