using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData("success", "switch", "current-beta-revision")]
    [InlineData("error", "switch", "current-beta-revision")]
    [InlineData("empty", "refresh", "current-alpha-revision")]
    [InlineData("success", "reselect", "current-alpha-revision")]
    public async Task Skills_Should_Ignore_Superseded_Source_Observation_Results(
        string staleOutcome, string selectionChange, string expectedRevision)
    {
        const string firstSkill = "Execution audit fixture skill";
        const string secondSkill = "Source observation fixture beta";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("skills-observations", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, $"/skills?skillsObservationFixture={staleOutcome}");

        var registry = page.Locator("section.panel").Filter(new()
        {
            Has = page.GetByText("登錄簿、版本與綁定", new() { Exact = true })
        });
        var firstRow = registry.Locator("article.stack-item").Filter(new() { HasText = firstSkill });
        await firstRow.ClickAsync();
        await Expect(registry.GetByText($"{firstSkill} 明細", new() { Exact = true })).ToBeVisibleAsync();

        if (selectionChange == "refresh")
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "重新整理", Exact = true }).ClickAsync();
        }
        else if (selectionChange == "switch")
        {
            await registry.Locator("article.stack-item").Filter(new() { HasText = secondSkill }).ClickAsync();
        }
        else
        {
            await firstRow.ClickAsync();
        }

        var details = registry.Locator(".subpanel");
        await Expect(details).ToContainTextAsync(expectedRevision);

        // Preview releases the fixture's blocked first read and renders after its continuation.
        var import = page.Locator("#skill-import-panel");
        await FillSkillImportFixtureAsync(import);
        await import.GetByRole(AriaRole.Button, new() { Name = "預覽", Exact = true }).PressAsync("Enter");
        await Expect(import.GetByRole(AriaRole.Status)).ToContainTextAsync("預覽已完成");
        await Expect(details).ToContainTextAsync(expectedRevision);
        await Expect(details).Not.ToContainTextAsync("stale-alpha-revision");
        await Expect(page.Locator(".inline-error")).ToHaveCountAsync(0);
    }

    [Theory]
    [InlineData(1366, 768)]
    [InlineData(768, 900)]
    [InlineData(390, 844)]
    [InlineData(320, 384)]
    public async Task Agent_Executions_Should_Keep_Content_Reachable(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("execution-layout", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/agent-executions?skillsExecutionFixture=true");
        await Expect(page.GetByRole(AriaRole.Row).Filter(new() { HasText = "browser-audit-repository" })).ToBeVisibleAsync();
        await VerifyLayoutAsync("zh-Hant", "Agent 執行", "近期執行", "狀態", "已完成", "檢視", "執行稽核明細");
        await page.EvaluateAsync("document.querySelector('.content').scrollTop = 0");
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await VerifyLayoutAsync("en", "Agent executions", "Recent executions", "Status", "Completed", "View", "Execution audit details");

        await page.ReloadAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Agent executions", Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "中文（繁體）", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Agent 執行", Exact = true })).ToBeVisibleAsync();

        async Task VerifyLayoutAsync(string language, string title, string recentTitle, string status, string completed, string view, string auditTitle)
        {
            await Expect(page.Locator(".page-viewport")).ToHaveAttributeAsync("lang", language);
            await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
            var heading = page.GetByRole(AriaRole.Heading, new() { Name = title, Exact = true });
            await Expect(heading).ToBeInViewportAsync();
            await Expect(page.GetByRole(AriaRole.Columnheader, new() { Name = status, Exact = true }).First).ToBeVisibleAsync();
            (await page.EvaluateAsync<bool>("""
                () => {
                    const topbar = document.querySelector('.topbar').getBoundingClientRect();
                    const heading = document.querySelector('.page-header h1').getBoundingClientRect();
                    const subtitle = document.querySelector('.page-subtitle');
                    const main = document.querySelector('.content');
                    return heading.top >= topbar.bottom && main.scrollWidth <= main.clientWidth + 1
                        && subtitle.scrollHeight <= subtitle.clientHeight + 1;
                }
                """)).Should().BeTrue($"the title, subtitle and content must fit at {width} CSS px in {language}");
            await CaptureAsync(language, "top");

            var recent = page.GetByRole(AriaRole.Region, new() { Name = recentTitle, Exact = true });
            var row = recent.GetByRole(AriaRole.Row).Filter(new() { HasText = "browser-audit-repository" });
            await Expect(row).ToContainTextAsync(completed);
            await Expect(row).ToContainTextAsync("2024/10/04");
            await Expect(row).ToContainTextAsync(new Regex(@"\bv\d+\b"));
            await recent.FocusAsync();
            await Expect(recent).ToBeFocusedAsync();
            if (width <= 390)
            {
                await recent.PressAsync("ArrowRight");
                await page.WaitForFunctionAsync("element => element.scrollLeft > 0", await recent.ElementHandleAsync());
            }

            var auditButton = row.GetByRole(AriaRole.Button, new() { Name = view });
            await page.Keyboard.PressAsync("Tab");
            await Expect(auditButton).ToBeFocusedAsync();
            await page.WaitForFunctionAsync("""
                button => {
                    const bounds = button.getBoundingClientRect();
                    const topbar = document.querySelector('.topbar').getBoundingClientRect();
                    return bounds.top >= topbar.bottom
                        && button.contains(document.elementFromPoint(bounds.x + bounds.width / 2, bounds.y + bounds.height / 2));
                }
                """, await auditButton.ElementHandleAsync());
            await auditButton.PressAsync("Enter");
            var audit = page.GetByRole(AriaRole.Region, new() { Name = auditTitle, Exact = true });
            await Expect(audit.GetByRole(AriaRole.Row).Filter(new() { HasText = "browser-audit-completion" }))
                .ToContainTextAsync(completed);
            await audit.ScrollIntoViewIfNeededAsync();
            await CaptureAsync(language, "audit");
        }

        Task<byte[]> CaptureAsync(string language, string scene)
            => page.ScreenshotAsync(new()
            {
                Path = Path.Combine(_fixture.ArtifactDirectory, $"agent-executions-{width}-{language}-{scene}.png")
            });
    }

    [Fact]
    public async Task Service_Resources_Should_Open_From_Live_Monitoring_And_Keep_Its_Own_Table()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("service-resources", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/monitoring");
        var main = page.GetByRole(AriaRole.Main);
        await Expect(main.GetByText("核心狀態", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(main.Locator(".monitoring-containers-table")).ToHaveCountAsync(0);

        await main.GetByRole(AriaRole.Link, new() { Name = "服務資源", Exact = true }).ClickAsync();
        await Expect(main.GetByRole(AriaRole.Heading, new() { Name = "服務資源", Exact = true })).ToBeVisibleAsync();
        var resources = main.GetByRole(AriaRole.Region, new() { Name = "Compose 服務資源", Exact = true });
        await resources.FocusAsync();
        await Expect(resources).ToBeFocusedAsync();
        await Expect(resources.GetByRole(AriaRole.Columnheader, new() { Name = "重啟次數 (Restart)", Exact = true })).ToBeVisibleAsync();
        await Expect(main.Locator(".monitoring-context-savings-panel")).ToHaveCountAsync(0);

        await main.GetByRole(AriaRole.Link, new() { Name = "即時監控", Exact = true }).ClickAsync();
        await Expect(main.GetByRole(AriaRole.Heading, new() { Name = "狀態監控", Exact = true })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Skills_And_Executions_Should_Read_Back_The_Same_Execution_In_Audit_Details()
    {
        const string fixtureQuery = "?skillsExecutionFixture=true";
        const string executionId = "483d7042-fcab-4351-94bc-142ea3435546";
        const string skillName = "Execution audit fixture skill";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("skills-executions", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/agent-executions" + fixtureQuery);

        var recentExecution = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "browser-audit-repository" });
        await Expect(recentExecution).ToContainTextAsync("已完成");
        await recentExecution.GetByRole(AriaRole.Button, new() { NameRegex = new("^檢視執行稽核 ") }).ClickAsync();

        var executionAudit = page.Locator("section.panel").Filter(new()
        {
            Has = page.GetByText("執行稽核明細", new() { Exact = true })
        });
        await Expect(executionAudit).ToContainTextAsync(executionId);
        await Expect(executionAudit).ToContainTextAsync(new string('b', 64));
        await Expect(executionAudit.GetByRole(AriaRole.Row).Filter(new() { HasText = "browser-audit-completion" }))
            .ToContainTextAsync("已完成");
        await Expect(recentExecution).Not.ToContainTextAsync(new Regex(@"lease[-_\s]?token", RegexOptions.IgnoreCase));
        await Expect(executionAudit).Not.ToContainTextAsync(new Regex(@"lease[-_\s]?token", RegexOptions.IgnoreCase));

        var skillsLink = page.Locator(".domain-surface-nav").GetByRole(AriaRole.Link, new() { Name = "Agent 技能", Exact = true });
        await Expect(skillsLink).ToHaveAttributeAsync("href", "/skills");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/skills" + fixtureQuery).ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

        var skillAudit = page.Locator("section.panel").Filter(new()
        {
            Has = page.GetByText("執行選用稽核", new() { Exact = true })
        }).Locator("article.stack-item").Filter(new() { HasText = executionId });
        await Expect(skillAudit).ToContainTextAsync(skillName);
        await Expect(skillAudit).ToContainTextAsync("1.2.3");
        await Expect(skillAudit).ToContainTextAsync("已固定");
        await Expect(skillAudit).ToContainTextAsync(new string('a', 12));

        var registry = page.Locator("section.panel").Filter(new()
        {
            Has = page.GetByText("登錄簿、版本與綁定", new() { Exact = true })
        });
        await registry.Locator("article.stack-item").Filter(new() { HasText = skillName }).ClickAsync();
        var version = registry.GetByRole(AriaRole.Row).Filter(new() { HasText = "1.2.3" });
        await Expect(version).ToContainTextAsync("已發布");
        await Expect(version).ToContainTextAsync("預設版本");
        await Expect(version).ToContainTextAsync(new string('a', 12));
    }
}

public sealed class AgentExecutionsScopeTests
{
    [Fact]
    public async Task Account_change_rebinds_the_same_project_and_discards_the_old_audit()
    {
        var authentication = new ExecutionAuthentication();
        var originalAccount = await DashboardExportAccount.RequireAsync(authentication);
        var original = CreateExecution("ContextHub", "original-account-repository");
        var current = CreateExecution("ContextHub", "current-account-repository");
        var pending = new TaskCompletionSource<AgentExecutionResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        var summaryAccounts = new List<DashboardExportAccount>();
        var detailAccounts = new List<DashboardExportAccount>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (name, args) =>
        {
            args[1].Should().BeOfType<DashboardExportAccount>();
            var account = (DashboardExportAccount)args[1]!;
            if (name == nameof(IContextHubApiClient.GetAgentExecutionDashboardAsync))
            {
                summaryAccounts.Add(account);
                return Task.FromResult(Summary(account == originalAccount ? original : current));
            }
            detailAccounts.Add(account);
            if (account != originalAccount) return Task.FromResult<AgentExecutionResult?>(current);
            started.TrySetResult();
            return pending.Task;
        };
        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<NavigationManager>(new ExecutionTestNavigation()).BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<AgentExecutions>();
        RenderedText(renderer).Should().Contain(original.RepositoryId);
        var oldRead = ClickAsync(renderer, "檢視");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            await renderer.Dispatcher.InvokeAsync(authentication.SwitchAccount);
            await renderer.FlushAsync();
            var currentAccount = await DashboardExportAccount.RequireAsync(authentication);
            RenderedText(renderer).Should().Contain(current.RepositoryId).And.NotContain(original.RepositoryId);

            pending.SetResult(original);
            await oldRead.WaitAsync(timeout.Token);
            RenderedText(renderer).Should().NotContain(original.Id.ToString()).And.NotContain("執行稽核明細");
            await ClickAsync(renderer, "檢視");
            RenderedText(renderer).Should().Contain(current.Id.ToString());
            summaryAccounts.Should().Equal(originalAccount, currentAccount);
            detailAccounts.Should().Equal(originalAccount, currentAccount);
        }
        finally
        {
            pending.TrySetCanceled();
            await oldRead;
        }
    }

    [Fact]
    public async Task Authorization_failure_clears_the_previous_execution_queue()
    {
        var execution = CreateExecution("ContextHub", "previous-repository");
        var reads = 0;
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (name, _) =>
            name != nameof(IContextHubApiClient.GetAgentExecutionDashboardAsync)
                ? throw new InvalidOperationException(name)
                : ++reads == 1 ? Task.FromResult(Summary(execution))
                    : Task.FromException<AgentExecutionDashboardResult>(
                        new HttpRequestException("Synthetic denial.", null, System.Net.HttpStatusCode.Forbidden));
        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider>(new ExecutionAuthentication())
            .AddSingleton<NavigationManager>(new ExecutionTestNavigation()).BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<AgentExecutions>();
        RenderedText(renderer).Should().Contain(execution.RepositoryId);

        await SubmitProjectAsync(renderer);

        RenderedText(renderer).Should().NotContain(execution.RepositoryId).And.Contain("目前帳號無法讀取此執行資料");
    }

    [Fact]
    public async Task Summary_with_mismatched_project_or_rows_is_cleared_before_retry()
    {
        var current = CreateExecution("contexthub", "current-repository");
        var other = CreateExecution("other-project", "other-repository");
        var responses = new Queue<AgentExecutionDashboardResult>(
            [Summary(current), Summary(other), Summary(current) with { Recent = [current, other] }, Summary(current)]);
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (name, _) =>
            name == nameof(IContextHubApiClient.GetAgentExecutionDashboardAsync)
                ? Task.FromResult(responses.Dequeue())
                : throw new InvalidOperationException($"Unexpected Executions client method {name}.");

        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider>(new ExecutionAuthentication())
            .AddSingleton<NavigationManager>(new ExecutionTestNavigation()).BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<AgentExecutions>();
        RenderedText(renderer).Should().Contain(current.RepositoryId);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await SubmitProjectAsync(renderer);
            RenderedText(renderer).Should().Contain("執行清單的專案與查詢不符")
                .And.NotContain(current.RepositoryId).And.NotContain(other.RepositoryId);
        }

        await SubmitProjectAsync(renderer);
        RenderedText(renderer).Should().Contain(current.RepositoryId).And.NotContain("執行清單的專案與查詢不符");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("execution")]
    [InlineData("work-item")]
    [InlineData("project")]
    [InlineData("package-execution")]
    [InlineData("package-work-item")]
    [InlineData("package-project")]
    public async Task Unavailable_or_mismatched_detail_clears_previous_audit_and_allows_retry(string mismatch)
    {
        var current = CreateExecution("ContextHub", "current-repository");
        var invalid = mismatch switch
        {
            "missing" => null,
            "execution" => current with { Id = Guid.NewGuid() },
            "work-item" => current with { WorkItemId = Guid.NewGuid() },
            "project" => current with { ProjectId = "other-project" },
            "package-execution" => current with { Package = current.Package with { ExecutionId = Guid.NewGuid() } },
            "package-work-item" => current with { Package = current.Package with { WorkItemId = Guid.NewGuid() } },
            "package-project" => current with { Package = current.Package with { ProjectId = "other-project" } },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        var responses = new Queue<AgentExecutionResult?>([current, invalid, current]);
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (name, args) => name switch
        {
            nameof(IContextHubApiClient.GetAgentExecutionDashboardAsync) => Task.FromResult(Summary(current)),
            nameof(IContextHubApiClient.GetAgentExecutionAsync) when (Guid)args[0]! == current.Id => Task.FromResult(responses.Dequeue()),
            _ => throw new InvalidOperationException($"Unexpected Executions client method {name}.")
        };

        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider>(new ExecutionAuthentication())
            .AddSingleton<NavigationManager>(new ExecutionTestNavigation()).BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<AgentExecutions>();
        await ClickAsync(renderer, "檢視");
        RenderedText(renderer).Should().Contain("執行稽核明細").And.Contain(current.Id.ToString());

        await ClickAsync(renderer, "檢視");
        RenderedText(renderer).Should().NotContain("執行稽核明細").And.NotContain(current.Id.ToString())
            .And.Contain(mismatch == "missing" ? "目前無法讀取此執行紀錄" : "執行紀錄的識別與所選項目不符");

        await ClickAsync(renderer, "檢視");
        RenderedText(renderer).Should().Contain("執行稽核明細").And.Contain(current.Id.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execution_audit_retry_uses_the_same_scope_without_reloading_the_queue(bool denied)
    {
        var authentication = new ExecutionAuthentication();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var execution = CreateExecution("ContextHub", "retry-repository");
        var dashboardReads = 0;
        var executionReads = new List<Guid>();
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (name, args) =>
        {
            args[1].Should().Be(account);
            if (name == nameof(IContextHubApiClient.GetAgentExecutionDashboardAsync))
            {
                dashboardReads++;
                args[0].Should().Be(execution.ProjectId);
                return Task.FromResult(Summary(execution));
            }

            name.Should().Be(nameof(IContextHubApiClient.GetAgentExecutionAsync));
            executionReads.Add((Guid)args[0]!);
            if (executionReads.Count == 1)
                return Task.FromException<AgentExecutionResult?>(new HttpRequestException(null, null, System.Net.HttpStatusCode.ServiceUnavailable));
            return denied
                ? Task.FromException<AgentExecutionResult?>(new HttpRequestException(null, null, System.Net.HttpStatusCode.Forbidden))
                : Task.FromResult<AgentExecutionResult?>(execution);
        };

        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<NavigationManager>(new ExecutionTestNavigation()).BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<AgentExecutions>();
        await ClickAsync(renderer, "檢視");
        RenderedText(renderer).Should().Contain("503");

        await ClickAsync(renderer, "重試稽核讀取");
        dashboardReads.Should().Be(1);
        executionReads.Should().Equal(execution.Id, execution.Id);
        var rendered = RenderedText(renderer);
        rendered.Should().NotContain("重試稽核讀取");
        if (denied)
            rendered.Should().Contain("目前帳號無法讀取此執行資料").And.NotContain(execution.RepositoryId).And.NotContain("執行稽核明細");
        else
            rendered.Should().Contain(execution.RepositoryId).And.Contain("執行稽核明細").And.Contain(execution.Id.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Project_change_discards_late_execution_summary_and_detail(bool failOldRequests)
    {
        const string nextProject = "next-project";
        const string staleError = "old-scope failure";
        var original = CreateExecution("ContextHub", "old-repository");
        var current = CreateExecution(nextProject, "current-repository");
        var oldSummary = new TaskCompletionSource<AgentExecutionDashboardResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldDetail = new TaskCompletionSource<AgentExecutionResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var projectReads = new List<string>();
        var detailReads = new List<Guid>();
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (name, args) => name switch
        {
            nameof(IContextHubApiClient.GetAgentExecutionDashboardAsync) => ReadSummaryAsync((string)args[0]!),
            nameof(IContextHubApiClient.GetAgentExecutionAsync) => ReadDetailAsync((Guid)args[0]!),
            _ => throw new InvalidOperationException($"Unexpected Executions client method {name}.")
        };

        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider>(new ExecutionAuthentication())
            .AddSingleton<NavigationManager>(new ExecutionTestNavigation()).BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<AgentExecutions>();
        RenderedText(renderer).Should().Contain(original.RepositoryId);

        var pendingDetail = ClickAsync(renderer, "檢視");
        var pendingSummary = SubmitProjectAsync(renderer);
        try
        {
            await renderer.FlushAsync();
            projectReads.Should().Equal(original.ProjectId, original.ProjectId);
            detailReads.Should().Equal(original.Id);

            var projectInput = renderer.Elements().Single(element => element.Tag == "input" && element.Events.ContainsKey("oninput"));
            await renderer.DispatchAsync(projectInput, "oninput", new ChangeEventArgs { Value = $" {nextProject} " });
            RenderedText(renderer).Should().NotContain(original.RepositoryId).And.NotContain("此專案尚無執行紀錄。");
            await SubmitProjectAsync(renderer);
            RenderedText(renderer).Should().Contain(current.RepositoryId).And.NotContain(original.RepositoryId);

            if (failOldRequests)
            {
                oldSummary.SetException(new InvalidOperationException(staleError));
                oldDetail.SetException(new InvalidOperationException(staleError));
            }
            else
            {
                oldSummary.SetResult(Summary(original));
                oldDetail.SetResult(original);
            }

            await Task.WhenAll(pendingDetail, pendingSummary);
            RenderedText(renderer).Should().Contain(current.RepositoryId).And.NotContain(original.RepositoryId)
                .And.NotContain(original.Id.ToString()).And.NotContain(staleError).And.NotContain("執行稽核明細");

            await ClickAsync(renderer, "檢視");
            RenderedText(renderer).Should().Contain("執行稽核明細").And.Contain(current.Id.ToString());
            projectReads.Should().Equal(original.ProjectId, original.ProjectId, nextProject);
            detailReads.Should().Equal(original.Id, current.Id);
        }
        finally
        {
            oldSummary.TrySetResult(Summary(original));
            oldDetail.TrySetResult(original);
            await Task.WhenAll(pendingDetail, pendingSummary);
        }

        Task<AgentExecutionDashboardResult> ReadSummaryAsync(string projectId)
        {
            projectReads.Add(projectId);
            return projectId == nextProject ? Task.FromResult(Summary(current))
                : projectReads.Count == 1 ? Task.FromResult(Summary(original)) : oldSummary.Task;
        }

        Task<AgentExecutionResult?> ReadDetailAsync(Guid executionId)
        {
            detailReads.Add(executionId);
            return executionId == original.Id ? oldDetail.Task : Task.FromResult<AgentExecutionResult?>(current);
        }
    }

    private static Task ClickAsync(WorkItemEditorTestRenderer renderer, string text)
    {
        var button = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == text);
        return renderer.DispatchAsync(button, "onclick", new MouseEventArgs());
    }

    private static Task SubmitProjectAsync(WorkItemEditorTestRenderer renderer)
        => renderer.DispatchAsync(
            renderer.Elements().Single(element => element.Tag == "form" && Equals(element.Attribute("id"), "execution-project-query")),
            "onsubmit", EventArgs.Empty);

    private static string RenderedText(WorkItemEditorTestRenderer renderer)
        => string.Join(" ", renderer.Elements().Select(element => element.Text));

    private static AgentExecutionDashboardResult Summary(AgentExecutionResult execution)
        => new(execution.ProjectId, new Dictionary<AgentExecutionStatus, int> { [execution.Status] = 1 }, 0, 0, 0, [execution]);

    private static AgentExecutionResult CreateExecution(string projectId, string repository)
    {
        var id = Guid.NewGuid();
        var workItem = Guid.NewGuid();
        var package = new AgentExecutionPackage("fixture", id, workItem, projectId, repository, "Execution fixture",
            [], [], [], [], [], "fixture-agent", [], "fixture", null);
        var now = DateTimeOffset.UnixEpoch;
        return new(id, workItem, null, projectId, repository, "fixture-agent", AgentExecutionStatus.Completed,
            0, 1, 1, "fixture-worker", 1, null, string.Empty, "{}", new string('a', 64), package, now, now, now, now);
    }

    private sealed class ExecutionTestNavigation : NavigationManager
    {
        public ExecutionTestNavigation() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/agent-executions");
    }

    private sealed class ExecutionAuthentication : AuthenticationStateProvider
    {
        private Guid _tenant = Guid.NewGuid();
        private Guid _user = Guid.NewGuid();

        public void SwitchAccount()
        {
            _tenant = Guid.NewGuid();
            _user = Guid.NewGuid();
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new("contexthub:tenant_id", _tenant.ToString("D")), new("contexthub:user_id", _user.ToString("D"))], "test"))));
    }
}
