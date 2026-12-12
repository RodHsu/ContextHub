using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class OperationsAssessmentPanelTests
{
    private const string SelectionText = "選擇專案以查看近 24 小時的評估紀錄。";
    private const string LoadingText = "正在載入檔案安全評估。";
    private const string DeniedText = "沒有檢視此專案檔案安全評估的權限。";
    private const string UnavailableText = "目前無法取得此專案的檔案安全評估。";
    private const string ErrorText = "無法載入檔案安全評估，請刷新後再試。";
    private const string Primary = "ContextHub";
    private const string Secondary = "dashboard-test-secondary";
    private static readonly DateTimeOffset EndUtc = new(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(PlatformBackgroundRunStatus.Pending, false, true, 0, "進行中")]
    [InlineData(PlatformBackgroundRunStatus.Running, false, true, 0, "進行中")]
    [InlineData(PlatformBackgroundRunStatus.RetryScheduled, false, true, 1, "已排程重試")]
    [InlineData(PlatformBackgroundRunStatus.Cancelled, false, true, 0, "未完成")]
    [InlineData(PlatformBackgroundRunStatus.Completed, false, true, 0, "未完成")]
    [InlineData(PlatformBackgroundRunStatus.Completed, true, false, 0, "未確認")]
    [InlineData(PlatformBackgroundRunStatus.Completed, true, true, 0, "正常")]
    [InlineData(PlatformBackgroundRunStatus.Completed, true, true, 1, "需注意")]
    [InlineData(PlatformBackgroundRunStatus.DeadLetter, false, true, 0, "需注意")]
    public async Task Operations_summarizes_both_run_modes_using_actual_completion_evidence(
        PlatformBackgroundRunStatus status, bool coverageComplete, bool authoritative, long failed, string summary)
    {
        var run = new DashboardBackgroundRunResult(Guid.NewGuid(), Primary, "activity-v1", PlatformBackgroundMode.Incremental, status,
            Generation: 1, AuthoritySequenceBoundary: 18, Cursor: coverageComplete ? 18 : 10, Expected: 18,
            Scanned: coverageComplete ? 18 : 10, CoverageComplete: coverageComplete, Stale: 0, Drift: 0, Repaired: 0,
            Rebuilt: 0, Failed: failed, Attempt: 1, MaxAttempts: 3, UpdatedAtUtc: EndUtc,
            CompletedAtUtc: status == PlatformBackgroundRunStatus.Completed ? EndUtc : null, FailureCode: string.Empty,
            IsAuthoritative: authoritative);
        var api = new OperationsApi
        {
            ProjectOperations = response => response with
            {
                IncrementalRuns = [run],
                FullReconciliationRuns = [run with { Mode = PlatformBackgroundMode.Full }]
            }
        };
        using var services = Services(api.Client);
        await using var renderer = Renderer(services);

        await renderer.MountAsync<Operations>();

        var cards = renderer.Elements().Where(element => Equals(element.Attribute("class"), "panel operations-path-card"));
        cards.Should().HaveCount(2).And.OnlyContain(card => card.Text.Contains(summary, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "部分已有提交事件的範圍尚未讀到投影。")]
    [InlineData(true, "投影資料超出本次讀取上限")]
    [InlineData(null, "目前無法確認投影覆蓋範圍。")]
    public async Task Operations_hides_totals_for_uncovered_or_truncated_projections_and_restores_them_after_refresh(
        bool? truncated, string message)
    {
        var api = new OperationsApi();
        var current = new DashboardProjectionStateResult(Primary, 2, 18, 18, 0, EndUtc, null, false);
        api.ProjectOperations = result => result with
        {
            Projections = truncated == true ? [current] : [],
            ProjectionCoverage = truncated is { } isTruncated
                ? new DashboardProjectionCoverageResult(!isTruncated, isTruncated)
                : null
        };
        using var services = Services(api.Client);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();

        ProjectionCardText(renderer).Should().Contain(message)
            .And.MatchRegex(@"未確認\s+尚未同步的事件")
            .And.MatchRegex(@"過期範圍\s+未確認")
            .And.MatchRegex(@"最新重建版本\s+未確認");

        api.ProjectOperations = result => result with
        {
            Projections = [current],
            ProjectionCoverage = new DashboardProjectionCoverageResult(false, false)
        };
        await RefreshAsync(renderer);

        ProjectionCardText(renderer).Should().NotContain("未確認").And.NotContain("投影覆蓋不完整")
            .And.MatchRegex(@"0\s+尚未同步的事件")
            .And.MatchRegex(@"過期範圍\s+0")
            .And.MatchRegex(@"最新重建版本\s+2");
    }

    [Fact]
    public async Task Operations_keeps_the_current_project_snapshot_on_refresh_failure_and_hides_it_on_scope_change()
    {
        var api = new OperationsApi();
        using var services = Services(api.Client);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();
        await SelectProjectAsync(renderer, Primary);

        var failure = new HttpRequestException("Synthetic Operations failure.", null, HttpStatusCode.ServiceUnavailable);
        api.CompleteOperations = (_, _) => Task.FromException<DashboardOperationsResult>(failure);
        await RefreshAsync(renderer);
        renderer.Elements().Should().Contain(element => Equals(element.Attribute("class"), "panel dashboard-async-state dashboard-async-state-degraded"));
        renderer.Elements().Should().Contain(element => Equals(element.Attribute("class"), "operations-authority-grid"));

        var oldResponse = new TaskCompletionSource<DashboardOperationsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadNewProject = new TaskCompletionSource<DashboardOperationsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        DashboardOperationsResult? priorSnapshot = null;
        api.CompleteOperations = (project, snapshot) =>
        {
            if (project == Secondary) return loadNewProject.Task;
            priorSnapshot = snapshot;
            return oldResponse.Task;
        };
        // Capture the enabled selector to simulate a queued project change racing with refresh.
        var selector = ProjectSelector(renderer);
        var oldRefresh = RefreshAsync(renderer);
        Task newRefresh = Task.CompletedTask;
        try
        {
            await renderer.FlushAsync();
            newRefresh = renderer.DispatchAsync(selector, "onchange", new ChangeEventArgs { Value = Secondary });
            await renderer.FlushAsync();
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("class"), "panel dashboard-async-state dashboard-async-state-loading"));
            renderer.Elements().Should().NotContain(element => Equals(element.Attribute("class"), "operations-authority-grid"));

            loadNewProject.SetException(failure);
            await newRefresh;
            priorSnapshot.Should().NotBeNull();
            oldResponse.SetResult(priorSnapshot!);
            await oldRefresh;
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("class"), "panel dashboard-async-state dashboard-async-state-error"));
            renderer.Elements().Should().NotContain(element => Equals(element.Attribute("class"), "operations-authority-grid"));
            renderer.Elements().Should().Contain(element => element.Tag == "option" && Equals(element.Attribute("value"), Primary));
        }
        finally
        {
            loadNewProject.TrySetCanceled();
            oldResponse.TrySetCanceled();
            await Task.WhenAll(oldRefresh, newRefresh);
        }
    }

    [Theory]
    [InlineData(Secondary)]
    [InlineData(ProjectContext.AllProjectIdsSentinel)]
    [InlineData(null)]
    [InlineData("")]
    public async Task Operations_rejects_a_wrong_response_scope_and_keeps_only_a_verified_snapshot(string? echoedScope)
    {
        const int verifiedSequence = 81725;
        const int foreignSequence = 92836;
        var accountPrincipal = TestPrincipal();
        var api = new OperationsApi();
        using var services = Services(api.Client, new FixtureAuthentication(accountPrincipal));
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();

        api.CompleteOperations = (_, snapshot) => Task.FromResult(WithWrongScope(snapshot));
        await SelectProjectAsync(renderer, Primary);
        HasPanel("panel dashboard-async-state dashboard-async-state-error").Should().BeTrue();
        HasPanel("operations-authority-grid").Should().BeFalse();
        ShowsSequence(foreignSequence).Should().BeFalse();

        api.CompleteOperations = (_, snapshot) => Task.FromResult(snapshot with
        {
            ProjectScope = Primary.ToLowerInvariant(),
            Authority = snapshot.Authority with { LatestSequence = verifiedSequence }
        });
        await RefreshAsync(renderer);
        ShowsSequence(verifiedSequence).Should().BeTrue();
        HasPanel("panel dashboard-async-state dashboard-async-state-error").Should().BeFalse();

        api.CompleteOperations = (_, snapshot) => Task.FromResult(WithWrongScope(snapshot));
        await RefreshAsync(renderer);
        HasPanel("panel dashboard-async-state dashboard-async-state-degraded").Should().BeTrue();
        ShowsSequence(verifiedSequence).Should().BeTrue();
        ShowsSequence(foreignSequence).Should().BeFalse();

        DashboardOperationsResult WithWrongScope(DashboardOperationsResult snapshot) => snapshot with
        {
            ProjectScope = echoedScope!,
            Authority = snapshot.Authority with { LatestSequence = foreignSequence }
        };
        bool HasPanel(string cssClass) => renderer.Elements().Any(element => Equals(element.Attribute("class"), cssClass));
        bool ShowsSequence(int sequence) => renderer.Elements().Any(element => element.Tag == "strong" &&
            element.Text.Trim() == DashboardFormatting.Integer(sequence));
    }

    [Fact]
    public async Task Refresh_and_scope_changes_clear_previous_counts_and_discard_late_results()
    {
        var pendingRefresh = new TaskCompletionSource<ManagedFileAssessmentMonitorResult>();
        var api = new OperationsApi();
        api.Read = (project, _) => project == Secondary ? Task.FromResult(Result(0, 0, 0))
            : api.AssessmentProjects.Count == 1 ? Task.FromResult(Result(91, 27, 13)) : pendingRefresh.Task;
        using var services = Services(api.Client);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();

        Panel(renderer).Text.Should().Contain(SelectionText).And.NotContain("已套用");
        api.AssessmentProjects.Should().BeEmpty();

        await SelectProjectAsync(renderer, Primary);
        AssertCounts(renderer, applied: 91, unavailable: 27, unsupported: 13);

        var refresh = RefreshAsync(renderer);
        try
        {
            await renderer.FlushAsync();
            Panel(renderer).Text.Should().Contain(LoadingText).And.NotContain("91").And.NotContain("已套用");

            await SelectProjectAsync(renderer, Secondary);
            AssertCounts(renderer, applied: 0, unavailable: 0, unsupported: 0);

            await renderer.Dispatcher.InvokeAsync(() => pendingRefresh.SetResult(Result(81, 61, 41)));
            await refresh;
            await renderer.FlushAsync();
            AssertCounts(renderer, applied: 0, unavailable: 0, unsupported: 0);
            Panel(renderer).Text.Should().NotContain("81").And.NotContain(LoadingText);
        }
        finally
        {
            await renderer.Dispatcher.InvokeAsync(() => pendingRefresh.TrySetResult(Result(81, 61, 41)));
            await refresh;
        }

        await RefreshAsync(renderer);
        AssertCounts(renderer, applied: 0, unavailable: 0, unsupported: 0);
        await SelectProjectAsync(renderer, ProjectContext.AllProjectIdsSentinel);
        Panel(renderer).Text.Should().Contain(SelectionText).And.NotContain("已套用");
        api.AssessmentProjects.Should().Equal(Primary, Primary, Secondary, Secondary);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, DeniedText)]
    [InlineData(HttpStatusCode.Forbidden, DeniedText)]
    [InlineData(HttpStatusCode.NotFound, UnavailableText)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ErrorText)]
    [InlineData(null, ErrorText)]
    public async Task Refresh_failure_hides_prior_values_and_reports_the_correct_state(HttpStatusCode? status, string message)
    {
        var api = new OperationsApi();
        using var services = Services(api.Client);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();
        await SelectProjectAsync(renderer, Primary);
        AssertCounts(renderer, applied: 45, unavailable: 23, unsupported: 17);

        const string privateDetail = "synthetic-private-detail";
        Exception failure = status is HttpStatusCode code ? new HttpRequestException(privateDetail, null, code) : new JsonException(privateDetail);
        api.Read = (_, _) => Task.FromException<ManagedFileAssessmentMonitorResult>(failure);
        await RefreshAsync(renderer);

        Panel(renderer).Text.Should().Contain(message).And.NotContain("45").And.NotContain(privateDetail).And.NotContain("已套用");
        api.AssessmentProjects.Should().Equal(Primary, Primary);
    }

    [Fact]
    public async Task Anonymous_or_unidentifiable_accounts_do_not_use_the_legacy_path()
    {
        var authentication = new FixtureAuthentication();
        var api = new OperationsApi();
        using var services = Services(api.Client, authentication);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<ManagedFileAssessmentPanel>(AssessmentParameters(0));
        api.AssessmentProjects.Should().ContainSingle().Which.Should().Be(Primary);
        api.AssessmentAccounts.Should().ContainSingle().Which.Should().BeNull();
        AssertCounts(renderer, 45, 23, 17);

        var incompleteIdentity = new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.Name, "incomplete"), new(ClaimTypes.Role, nameof(TenantUserRole.Owner)),
             new("contexthub:tenant_id", Guid.NewGuid().ToString("D"))], "Synthetic"));
        await renderer.Dispatcher.InvokeAsync(() => authentication.Publish(Task.FromResult(new AuthenticationState(incompleteIdentity))));
        await renderer.FlushAsync();
        Panel(renderer).Text.Should().Contain(DeniedText).And.NotContain("已套用");

        await renderer.Dispatcher.InvokeAsync(() => authentication.Publish(Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())))));
        await renderer.FlushAsync();
        Panel(renderer).Text.Should().Contain(DeniedText).And.NotContain("已套用");
        api.AssessmentProjects.Should().Equal(Primary);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Same_project_account_switch_drops_old_results_and_errors(bool oldCompletesFirst, bool oldFails)
    {
        var original = TestPrincipal();
        var current = TestPrincipal();
        var originalAccount = DashboardExportAccount.Require(original);
        var currentAccount = DashboardExportAccount.Require(current);
        var awaitingAuthentication = new TaskCompletionSource<AuthenticationState>();
        var priorResponse = new TaskCompletionSource<ManagedFileAssessmentMonitorResult>();
        var currentResponse = new TaskCompletionSource<ManagedFileAssessmentMonitorResult>();
        var authentication = new FixtureAuthentication(original);
        var api = new OperationsApi();
        api.ReadScoped = (_, account, _) => account == currentAccount ? currentResponse.Task
            : api.AssessmentProjects.Count == 1 ? Task.FromResult(Result(45, 23, 17)) : priorResponse.Task;
        using var services = Services(api.Client, authentication);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<ManagedFileAssessmentPanel>(AssessmentParameters(0));
        AssertCounts(renderer, 45, 23, 17);

        var refresh = renderer.UpdateAsync(AssessmentParameters(1));
        try
        {
            await renderer.FlushAsync();
            api.AssessmentAccounts.Should().Equal(originalAccount, originalAccount);
            await renderer.Dispatcher.InvokeAsync(() => authentication.Publish(awaitingAuthentication.Task));
            await renderer.FlushAsync();
            Panel(renderer).Text.Should().Contain(LoadingText).And.NotContain("已套用");

            if (oldCompletesFirst)
            {
                await CompletePriorAsync();
                Panel(renderer).Text.Should().Contain(LoadingText).And.NotContain("已套用").And.NotContain(DeniedText);
            }

            await renderer.Dispatcher.InvokeAsync(() => awaitingAuthentication.SetResult(new(current)));
            await renderer.FlushAsync();
            api.AssessmentProjects.Should().Equal(Primary, Primary, Primary);
            api.AssessmentAccounts.Should().Equal(originalAccount, originalAccount, currentAccount);
            await renderer.Dispatcher.InvokeAsync(() => currentResponse.SetResult(Result(71, 32, 25)));
            await renderer.FlushAsync();
            AssertCounts(renderer, 71, 32, 25);

            if (!oldCompletesFirst)
            {
                await CompletePriorAsync();
                AssertCounts(renderer, 71, 32, 25);
            }

            Panel(renderer).Text.Should().NotContain("89").And.NotContain(DeniedText).And.NotContain(LoadingText);
        }
        finally
        {
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                awaitingAuthentication.TrySetCanceled();
                priorResponse.TrySetCanceled();
                currentResponse.TrySetCanceled();
            });
            await refresh;
        }

        async Task CompletePriorAsync()
        {
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                if (oldFails)
                    priorResponse.SetException(new HttpRequestException("stale denial", null, HttpStatusCode.Forbidden));
                else
                    priorResponse.SetResult(Result(89, 78, 67));
            });
            await refresh;
            await renderer.FlushAsync();
        }
    }

    [Fact]
    public async Task Silent_account_change_before_readback_discards_the_summary()
    {
        var original = TestPrincipal();
        var originalAccount = DashboardExportAccount.Require(original);
        var authentication = new FixtureAuthentication(original);
        var api = new OperationsApi();
        api.ReadScoped = (_, _, _) =>
        {
            authentication.Set(TestPrincipal());
            return Task.FromResult(Result(99, 88, 77));
        };
        using var services = Services(api.Client, authentication);
        await using var renderer = Renderer(services);

        await renderer.MountAsync<ManagedFileAssessmentPanel>(AssessmentParameters(0));

        api.AssessmentAccounts.Should().ContainSingle().Which.Should().Be(originalAccount);
        Panel(renderer).Text.Should().Contain(DeniedText).And.NotContain("已套用").And.NotContain("99");
    }

    [Fact]
    public async Task Typed_client_delegates_the_captured_account_without_ambient_http_context()
    {
        const string payload = """
            {"fromUtc":"2026-12-02T08:00:00Z","toUtc":"2026-12-03T08:00:00Z","appliedCount":21,"scannerUnavailableCount":2,"parserUnsupportedCount":1}
            """;
        var principal = TestPrincipal();
        var account = DashboardExportAccount.Require(principal);
        using var transport = new AssessmentHandler(HttpStatusCode.OK, payload);
        using var delegation = new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport };
        using var http = new HttpClient(delegation) { BaseAddress = new("https://context-hub.example.test/") };

        var result = await new ContextHubApiClient(http).GetManagedFileAssessmentMonitorAsync("Team/One & Two", account, CancellationToken.None);

        result.Should().Be(Result(21, 2, 1));
        transport.Paths.Should().Equal("/api/dashboard/operations/managed-file-assessments?projectId=Team%2FOne%20%26%20Two");
        transport.ActorHeaders.Should().Equal((account.TenantId.ToString("D"), account.UserId.ToString("D")));
    }

    [Fact]
    public async Task Typed_client_escapes_the_project_and_preserves_a_valid_zero_summary()
    {
        const string payload = """
            {"fromUtc":"2026-12-02T08:00:00Z","toUtc":"2026-12-03T08:00:00Z","appliedCount":0,"scannerUnavailableCount":0,"parserUnsupportedCount":0}
            """;
        using var handler = new AssessmentHandler(HttpStatusCode.OK, payload);
        using var http = new HttpClient(handler) { BaseAddress = new("https://context-hub.example.test/") };

        var result = await new ContextHubApiClient(http).GetManagedFileAssessmentMonitorAsync("Team/One & Two", CancellationToken.None);

        result.Should().Be(Result(0, 0, 0));
        handler.Paths.Should().Equal("/api/dashboard/operations/managed-file-assessments?projectId=Team%2FOne%20%26%20Two");
    }

    [Fact]
    public async Task Typed_client_rejects_a_missing_required_count()
    {
        const string payload = """
            {"fromUtc":"2026-12-02T08:00:00Z","toUtc":"2026-12-03T08:00:00Z","appliedCount":0,"scannerUnavailableCount":0}
            """;
        using var handler = new AssessmentHandler(HttpStatusCode.OK, payload);
        using var http = new HttpClient(handler) { BaseAddress = new("https://context-hub.example.test/") };

        var read = () => new ContextHubApiClient(http).GetManagedFileAssessmentMonitorAsync("Team/One", CancellationToken.None);
        await read.Should().ThrowAsync<JsonException>();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Typed_client_preserves_the_direct_http_status(HttpStatusCode status)
    {
        using var handler = new AssessmentHandler(status, "{}");
        using var http = new HttpClient(handler) { BaseAddress = new("https://context-hub.example.test/") };

        var read = () => new ContextHubApiClient(http).GetManagedFileAssessmentMonitorAsync("Team/One", CancellationToken.None);
        var exception = await read.Should().ThrowAsync<HttpRequestException>();
        exception.Which.StatusCode.Should().Be(status);
        handler.Paths.Should().NotBeEmpty().And.OnlyContain(path =>
            path == "/api/dashboard/operations/managed-file-assessments?projectId=Team%2FOne");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Operations_clears_the_previous_account_scope_and_ignores_old_completions(bool previousFinishesFirst, bool previousFails)
    {
        var previous = TestPrincipal();
        var next = TestPrincipal();
        var previousAccount = DashboardExportAccount.Require(previous);
        var nextAccount = DashboardExportAccount.Require(next);
        var awaitingAuthentication = new TaskCompletionSource<AuthenticationState>();
        var previousRead = new TaskCompletionSource<DashboardOperationsResult>();
        var nextRead = new TaskCompletionSource<DashboardOperationsResult>();
        var authentication = new FixtureAuthentication(previous);
        var api = new OperationsApi();
        var previousOnly = "previous-account-project";
        var nextOnly = "next-account-project";
        DashboardOperationsResult? oldResult = null;
        DashboardOperationsResult? newResult = null;
        api.CompleteScopedOperations = (_, account, standard) =>
        {
            if (account == nextAccount)
            {
                newResult = standard with { KnownProjectIds = [Primary, nextOnly] };
                return nextRead.Task;
            }

            oldResult = standard with { KnownProjectIds = [Primary, previousOnly] };
            return api.OperationReads.Count == 3 ? previousRead.Task : Task.FromResult(oldResult);
        };
        using var services = Services(api.Client, authentication);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();
        await SelectProjectAsync(renderer, Primary);

        ProjectSelector(renderer).Attribute("value").Should().Be(Primary);
        ProjectOptions(renderer).Should().Contain(previousOnly);
        RefreshStatusText(renderer).Should().Contain("資料快照");
        var refresh = RefreshAsync(renderer);
        try
        {
            await renderer.FlushAsync();
            api.OperationReads.Should().Equal(
                (ProjectContext.AllProjectIdsSentinel, previousAccount), (Primary, previousAccount), (Primary, previousAccount));
            await renderer.Dispatcher.InvokeAsync(() => authentication.Publish(awaitingAuthentication.Task));
            await renderer.FlushAsync();
            AssertClearedContext();

            if (previousFinishesFirst)
            {
                await CompletePreviousAsync();
                AssertClearedContext();
            }

            await renderer.Dispatcher.InvokeAsync(() => awaitingAuthentication.SetResult(new(next)));
            await renderer.FlushAsync();
            api.OperationReads.Last().Should().Be((ProjectContext.AllProjectIdsSentinel, nextAccount));
            AssertClearedContext();
            newResult.Should().NotBeNull();
            await renderer.Dispatcher.InvokeAsync(() => nextRead.SetResult(newResult!));
            await renderer.FlushAsync();

            if (!previousFinishesFirst) await CompletePreviousAsync();

            ProjectSelector(renderer).Attribute("value").Should().Be(ProjectContext.AllProjectIdsSentinel);
            ProjectOptions(renderer).Should().Contain(Primary).And.Contain(nextOnly).And.NotContain(previousOnly);
            RefreshStatusText(renderer).Should().Contain("資料快照");
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("class"), "operations-authority-grid"));
            renderer.Elements().Should().NotContain(element => element.Text.Contains("old account failure", StringComparison.Ordinal));
        }
        finally
        {
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                awaitingAuthentication.TrySetCanceled();
                previousRead.TrySetCanceled();
                nextRead.TrySetCanceled();
            });
            await refresh;
        }

        void AssertClearedContext()
        {
            ProjectSelector(renderer).Attribute("value").Should().Be(ProjectContext.AllProjectIdsSentinel);
            ProjectOptions(renderer).Should().NotContain(Primary).And.NotContain(previousOnly);
            RefreshStatusText(renderer).Should().NotContain("資料快照").And.Contain("同步中");
            renderer.Elements().Should().NotContain(element => Equals(element.Attribute("class"), "operations-authority-grid"));
        }

        async Task CompletePreviousAsync()
        {
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                if (previousFails)
                    previousRead.SetException(new HttpRequestException("old account failure", null, HttpStatusCode.ServiceUnavailable));
                else
                    previousRead.SetResult(oldResult!);
            });
            await refresh;
            await renderer.FlushAsync();
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task Operations_keeps_cached_data_only_for_the_current_account_after_an_http_failure(HttpStatusCode status, bool remainsVisible)
    {
        var principal = TestPrincipal();
        var account = DashboardExportAccount.Require(principal);
        var authentication = new FixtureAuthentication(principal);
        var api = new OperationsApi();
        using var services = Services(api.Client, authentication);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();
        await SelectProjectAsync(renderer, Primary);

        api.CompleteOperations = (_, _) => Task.FromException<DashboardOperationsResult>(
            new HttpRequestException("synthetic service failure", null, status));
        await RefreshAsync(renderer);

        api.OperationReads.Should().Equal((ProjectContext.AllProjectIdsSentinel, account), (Primary, account), (Primary, account));
        ProjectSelector(renderer).Attribute("value").Should().Be(remainsVisible ? Primary : ProjectContext.AllProjectIdsSentinel);
        var visible = renderer.Elements().Any(element => Equals(element.Attribute("class"), "operations-authority-grid"));
        visible.Should().Be(remainsVisible);
        ProjectOptions(renderer).Contains(Primary, StringComparer.Ordinal).Should().Be(remainsVisible);
        RefreshStatusText(renderer).Contains("資料快照", StringComparison.Ordinal).Should().Be(remainsVisible);
    }

    [Fact]
    public async Task Operations_hides_the_snapshot_during_identity_confirmation_and_restores_it_for_the_same_account()
    {
        var principal = TestPrincipal();
        var account = DashboardExportAccount.Require(principal);
        var authentication = new FixtureAuthentication(principal);
        var awaitingAuthentication = new TaskCompletionSource<AuthenticationState>();
        var api = new OperationsApi();
        using var services = Services(api.Client, authentication);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();
        await SelectProjectAsync(renderer, Primary);
        api.CompleteOperations = (_, _) => Task.FromException<DashboardOperationsResult>(
            new HttpRequestException("synthetic transient failure", null, HttpStatusCode.ServiceUnavailable));

        try
        {
            await renderer.Dispatcher.InvokeAsync(() => authentication.Publish(awaitingAuthentication.Task));
            await renderer.FlushAsync();
            api.OperationReads.Should().HaveCount(2);
            ProjectSelector(renderer).Attribute("value").Should().Be(ProjectContext.AllProjectIdsSentinel);
            ProjectOptions(renderer).Should().NotContain(Primary);
            RefreshStatusText(renderer).Should().NotContain("資料快照");

            await renderer.Dispatcher.InvokeAsync(() => awaitingAuthentication.SetResult(new(principal)));
            await renderer.FlushAsync();

            api.OperationReads.Last().Should().Be((Primary, account));
            ProjectSelector(renderer).Attribute("value").Should().Be(Primary);
            ProjectOptions(renderer).Should().Contain(Primary);
            RefreshStatusText(renderer).Should().Contain("資料快照");
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("class"), "operations-authority-grid"));
        }
        finally
        {
            await renderer.Dispatcher.InvokeAsync(() => awaitingAuthentication.TrySetCanceled());
        }
    }

    [Fact]
    public async Task Operations_keeps_named_legacy_and_stops_all_reads_after_identity_loss()
    {
        var authentication = new FixtureAuthentication();
        var api = new OperationsApi();
        using var services = Services(api.Client, authentication);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();
        await SelectProjectAsync(renderer, Primary);
        api.OperationReads.Should().Equal((ProjectContext.AllProjectIdsSentinel, null), (Primary, null));
        ProjectOptions(renderer).Should().Contain(Primary);

        var anonymous = new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()));
        await renderer.Dispatcher.InvokeAsync(() => authentication.Publish(Task.FromResult(anonymous)));
        await renderer.FlushAsync();
        await RefreshAsync(renderer);
        api.OperationReads.Should().HaveCount(2);
        ProjectSelector(renderer).Attribute("value").Should().Be(ProjectContext.AllProjectIdsSentinel);
        ProjectOptions(renderer).Should().NotContain(Primary);
        RefreshStatusText(renderer).Should().NotContain("資料快照");
        renderer.Elements().Should().Contain(element => element.Text.Contains("沒有檢視營運資料的權限。", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Operations_clears_the_snapshot_and_stops_reads_when_the_same_account_becomes_a_member()
    {
        var principal = TestPrincipal();
        var authentication = new FixtureAuthentication(principal);
        var api = new OperationsApi();
        using var services = Services(api.Client, authentication);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();
        api.OperationReads.Should().ContainSingle();

        var member = new ClaimsPrincipal(new ClaimsIdentity(principal.Claims
            .Where(claim => claim.Type != ClaimTypes.Role).Append(new Claim(ClaimTypes.Role, nameof(TenantUserRole.Member))), "Synthetic"));
        await renderer.Dispatcher.InvokeAsync(() => authentication.Publish(Task.FromResult(new AuthenticationState(member))));
        await renderer.FlushAsync();
        await RefreshAsync(renderer);

        api.OperationReads.Should().ContainSingle();
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("class"), "operations-authority-grid") ||
            Equals(element.Attribute("id"), "managed-file-usage"));
        renderer.Elements().Should().Contain(element => element.Text.Contains("沒有檢視營運資料的權限。", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Operations_discards_a_response_if_the_provider_changed_without_notification()
    {
        var principal = TestPrincipal();
        var account = DashboardExportAccount.Require(principal);
        var authentication = new FixtureAuthentication(principal);
        var api = new OperationsApi();
        using var services = Services(api.Client, authentication);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();
        await SelectProjectAsync(renderer, Primary);
        api.CompleteOperations = (_, standard) =>
        {
            authentication.Set(TestPrincipal());
            return Task.FromResult(standard);
        };

        await RefreshAsync(renderer);

        api.OperationReads.Should().Equal((ProjectContext.AllProjectIdsSentinel, account), (Primary, account), (Primary, account));
        ProjectSelector(renderer).Attribute("value").Should().Be(ProjectContext.AllProjectIdsSentinel);
        ProjectOptions(renderer).Should().NotContain(Primary);
        RefreshStatusText(renderer).Should().NotContain("資料快照");
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("class"), "operations-authority-grid"));
    }

    [Theory]
    [InlineData(null, "/api/dashboard/operations")]
    [InlineData(ProjectContext.AllProjectIdsSentinel, "/api/dashboard/operations")]
    [InlineData("Team/One & Two", "/api/dashboard/operations?projectId=Team%2FOne%20%26%20Two")]
    public async Task Typed_operations_client_preserves_project_scope_and_delegates_without_ambient_http(string? projectId, string path)
    {
        var payload = await new FakeContextHubApiClient().GetOperationsAsync(projectId, CancellationToken.None);
        var account = DashboardExportAccount.Require(TestPrincipal());
        using var transport = new AssessmentHandler(HttpStatusCode.OK, JsonSerializer.Serialize(payload));
        using var delegation = new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport };
        using var http = new HttpClient(delegation) { BaseAddress = new("https://context-hub.example.test/") };

        var client = new ContextHubApiClient(http);
        var delegated = await client.GetOperationsAsync(projectId, account, CancellationToken.None);
        var legacy = await client.GetOperationsAsync(projectId, CancellationToken.None);

        delegated.Should().BeEquivalentTo(payload);
        legacy.Should().BeEquivalentTo(payload);
        transport.Paths.Should().Equal(path, path);
        transport.ActorHeaders.Should().Equal((account.TenantId.ToString("D"), account.UserId.ToString("D")), (null, null));
    }

    private static ParameterView AssessmentParameters(int refreshVersion)
        => ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(ManagedFileAssessmentPanel.ProjectId)] = Primary,
            [nameof(ManagedFileAssessmentPanel.RefreshVersion)] = refreshVersion
        });

    private static IEnumerable<string?> ProjectOptions(WorkItemEditorTestRenderer renderer)
        => renderer.Elements().Where(element => element.Tag == "option").Select(option => option.Attribute("value") as string);

    private static string RefreshStatusText(WorkItemEditorTestRenderer renderer)
        => renderer.Elements().Single(element => Equals(element.Attribute("class"), "refresh-status-primary-copy")).Text;
    private static ManagedFileAssessmentMonitorResult Result(long applied, long unavailable, long unsupported)
        => new(EndUtc.AddHours(-24), EndUtc, applied, unavailable, unsupported);

    private static void AssertCounts(WorkItemEditorTestRenderer renderer, long applied, long unavailable, long unsupported)
    {
        Regex.Replace(Panel(renderer).Text, "<[^>]+>", " ").Should().Contain("檔案安全評估")
            .And.MatchRegex($@"已套用\s+{applied}\b")
            .And.MatchRegex($@"掃描器不可用\s+{unavailable}\b")
            .And.MatchRegex($@"解析器不支援\s+{unsupported}\b");
    }

    private static WorkItemEditorElement Panel(WorkItemEditorTestRenderer renderer)
        => renderer.Elements().Single(element => Equals(element.Attribute("id"), "managed-file-assessments"));

    private static string ProjectionCardText(WorkItemEditorTestRenderer renderer)
        => Regex.Replace(renderer.Elements().Single(element =>
            Equals(element.Attribute("class"), "panel operations-authority-card operations-projection-card")).Text, "<[^>]+>", " ");

    private static WorkItemEditorElement ProjectSelector(WorkItemEditorTestRenderer renderer)
        => renderer.Elements().Single(element => element.Tag == "select" && element.Events.ContainsKey("onchange"));

    private static Task SelectProjectAsync(WorkItemEditorTestRenderer renderer, string project)
        => renderer.DispatchAsync(ProjectSelector(renderer), "onchange", new ChangeEventArgs { Value = project });

    private static Task RefreshAsync(WorkItemEditorTestRenderer renderer)
    {
        var button = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "刷新");
        return renderer.DispatchAsync(button, "onclick", new MouseEventArgs());
    }

    private static ServiceProvider Services(IContextHubApiClient api, FixtureAuthentication? authentication = null)
        => new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider>(authentication ?? new FixtureAuthentication())
            .AddSingleton<NavigationManager>(new TestNavigationManager()).BuildServiceProvider();

    private static WorkItemEditorTestRenderer Renderer(ServiceProvider services)
        => new(services, services.GetRequiredService<ILoggerFactory>());

    private static ClaimsPrincipal TestPrincipal() => new(new ClaimsIdentity(
        [new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
         new("contexthub:user_id", Guid.NewGuid().ToString("D")),
         new(ClaimTypes.Role, nameof(TenantUserRole.Admin))], "Synthetic"));

    private sealed class FixtureAuthentication(ClaimsPrincipal? principal = null) : AuthenticationStateProvider
    {
        private Task<AuthenticationState> _state = Task.FromResult(new AuthenticationState(principal ??
            new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.Name, "named-owner"), new(ClaimTypes.Role, nameof(TenantUserRole.Owner))], "Synthetic"))));

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => _state;

        public void Set(ClaimsPrincipal current) => _state = Task.FromResult(new AuthenticationState(current));

        public void Publish(Task<AuthenticationState> current)
        {
            _state = current;
            NotifyAuthenticationStateChanged(current);
        }
    }

    private sealed class AssessmentHandler(HttpStatusCode status, string payload) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<(string? Tenant, string? User)> ActorHeaders { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Method.Should().Be(HttpMethod.Get);
            Paths.Add(request.RequestUri!.PathAndQuery);
            ActorHeaders.Add((
                request.Headers.TryGetValues("X-ContextHub-Act-As-TenantId", out var tenants) ? tenants.Single() : null,
                request.Headers.TryGetValues("X-ContextHub-Act-As-UserId", out var users) ? users.Single() : null));
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/operations");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private sealed class OperationsApi
    {
        private readonly FakeContextHubApiClient _fallback = new();
        public Func<string, CancellationToken, Task<ManagedFileAssessmentMonitorResult>> Read { get; set; }
            = (_, _) => Task.FromResult(Result(45, 23, 17));
        public Func<DashboardOperationsResult, DashboardOperationsResult> ProjectOperations { get; set; } = result => result;
        public Func<string?, DashboardOperationsResult, Task<DashboardOperationsResult>> CompleteOperations { get; set; }
            = (_, result) => Task.FromResult(result);
        public Func<string?, DashboardExportAccount?, DashboardOperationsResult, Task<DashboardOperationsResult>>? CompleteScopedOperations { get; set; }
        public List<(string? Project, DashboardExportAccount? Account)> OperationReads { get; } = [];
        public List<string> AssessmentProjects { get; } = [];
        public List<DashboardExportAccount?> AssessmentAccounts { get; } = [];
        public Func<string, DashboardExportAccount?, CancellationToken, Task<ManagedFileAssessmentMonitorResult>>? ReadScoped { get; set; }
        public IContextHubApiClient Client { get; }

        public OperationsApi()
        {
            Client = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            ((FileMetadataReadTests.FileReadApiProxy)(object)Client).Handler = (name, args) => name switch
            {
                nameof(IContextHubApiClient.GetOperationsAsync) => ReadOperationsAsync((string?)args[0],
                    args.Length == 3 ? (DashboardExportAccount?)args[1] : null, (CancellationToken)args[^1]!),
                nameof(IContextHubApiClient.GetManagedFileAssessmentMonitorAsync) => ReadAssessmentsAsync((string)args[0]!,
                    args.Length == 3 ? (DashboardExportAccount?)args[1] : null, (CancellationToken)args[^1]!),
                _ => throw new InvalidOperationException($"Unexpected Operations client method {name}.")
            };
        }

        private async Task<DashboardOperationsResult> ReadOperationsAsync(string? project, DashboardExportAccount? account, CancellationToken cancellationToken)
        {
            OperationReads.Add((project, account));
            var result = await _fallback.GetOperationsAsync(project, cancellationToken);
            var snapshot = ProjectOperations(result with { KnownProjectIds = [Primary, Secondary] });
            return CompleteScopedOperations is { } read
                ? await read(project, account, snapshot)
                : await CompleteOperations(project, snapshot);
        }

        private Task<ManagedFileAssessmentMonitorResult> ReadAssessmentsAsync(string project, DashboardExportAccount? account,
            CancellationToken cancellationToken)
        {
            AssessmentProjects.Add(project);
            AssessmentAccounts.Add(account);
            return ReadScoped is { } read ? read(project, account, cancellationToken) : Read(project, cancellationToken);
        }
    }
}
