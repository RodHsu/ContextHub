using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> EvaluationCatalogViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(EvaluationCatalogViewports))]
    public async Task Evaluation_500_reads_back_the_profile_label_after_a_failed_run(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("evaluation-profile", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/evaluation?domainLoad=evaluation&evaluationRunFixture=true&evaluationProfileFixture=true", english);
        await page.ReloadAsync();
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        string Text(string zh, string en) => english ? en : zh;
        var suites = page.Locator(".evaluation-split-layout > section:first-child article");
        var detail = page.Locator(".evaluation-split-layout .detail-panel");
        var last = suites.Last.GetByRole(AriaRole.Button, new() { NameRegex = new("LOAD-SUITE-500") });
        await Expect(suites).ToHaveCountAsync(500);
        await last.PressAsync("Enter");
        var profile = detail.GetByRole(AriaRole.Textbox, new() { Name = Text("結果中的設定檔", "Profile in results"), Exact = true });
        await Expect(profile).ToHaveAttributeAsync("placeholder", Text("例如 compact 或 dense", "For example, compact or dense"));
        await Expect(profile).ToHaveAccessibleDescriptionAsync(Text(
            "評測使用目前啟用的嵌入模型。可輸入設定檔識別碼作為結果標記。留空時會記錄目前的設定檔。",
            "Runs use the active embedding model. Enter a profile ID to label the result, or leave blank to record the active profile."));
        await Expect(profile).ToHaveValueAsync(string.Empty);

        var run = detail.GetByRole(AriaRole.Button, new() { Name = Text("執行目前評測組", "Run selected suite"), Exact = true });
        var saved = detail.Locator(".definition-grid > div").Filter(new() { Has = page.GetByText(Text("記錄的設定檔", "Recorded profile"), new() { Exact = true }) }).Locator("dd");
        await run.PressAsync("Enter");
        await Expect(saved).ToHaveTextAsync("compact");
        await Expect(run).ToBeEnabledAsync();

        var customProfile = "PROFILE-自訂-" + new string('W', 88);
        await profile.FillAsync($"  {customProfile}  ");
        await profile.PressAsync("Tab");
        await run.PressAsync("Enter");
        await Expect(detail.GetByRole(AriaRole.Alert)).ToContainTextAsync("503");
        await Expect(saved).ToHaveTextAsync("compact");
        await Expect(profile).ToHaveValueAsync($"  {customProfile}  ");
        await run.PressAsync("Enter");
        await Expect(saved).ToHaveTextAsync(customProfile);
        await Expect(detail.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        await Expect(suites).ToHaveCountAsync(500);

        var overflow = await page.Locator("html, main").Or(saved).EvaluateAllAsync<int[]>(
            "elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
        await saved.ScrollIntoViewIfNeededAsync();
        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        var artifact = $"evaluation-profile-{width}-{(english ? "en" : "zh-Hant")}.png";
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, artifact) });
        var notice = page.GetByRole(AriaRole.Region, new() { Name = Text("操作通知", "Operation notifications"), Exact = true });
        await Expect(notice).ToContainTextAsync(Text("評測執行完成。", "Evaluation completed."));
        var overlaysResult = await saved.EvaluateAsync<bool>("""
            result => {
                const message = document.querySelector('.evaluation-page-stack .dashboard-toast-stack .toast');
                const noticeBox = message.getBoundingClientRect();
                const resultBox = result.getBoundingClientRect();
                return noticeBox.left < resultBox.right && noticeBox.right > resultBox.left &&
                    noticeBox.top < resultBox.bottom && noticeBox.bottom > resultBox.top;
            }
            """);
        overlaysResult.Should().BeFalse();
        var dismiss = notice.GetByRole(AriaRole.Button, new() { Name = Text("關閉通知", "Dismiss notifications"), Exact = true });
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = Text("重新整理", "Refresh"), Exact = true });
        await Expect(refresh).ToBeEnabledAsync();
        await dismiss.PressAsync("Enter");
        await Expect(notice.Locator(".toast")).ToHaveCountAsync(0);
        await Expect(refresh).ToBeFocusedAsync();
    }

    [Theory]
    [MemberData(nameof(EvaluationCatalogViewports))]
    public async Task Evaluation_500_catalog_denial_clears_the_cached_run(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("evaluation-catalog", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/evaluation?domainLoad=evaluation&evaluationRunFixture=true&evaluationCatalogRecovery=true", english);
        var suites = page.Locator(".evaluation-split-layout > section:first-child article");
        var final = suites.Last;
        var detail = page.Locator(".evaluation-split-layout .detail-panel");
        var result = detail.GetByText("EVAL-RESULT-1", new() { Exact = false });
        var catalog = page.Locator(".evaluation-page-stack > [role=alert]");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        var create = page.GetByRole(AriaRole.Button, new() { Name = english ? "Create suite" : "建立評測集", Exact = true });
        await Expect(suites).ToHaveCountAsync(500);
        await final.GetByRole(AriaRole.Button, new() { Name = english ? "Run" : "執行", Exact = true }).PressAsync("Enter");
        await Expect(catalog).ToContainTextAsync("503");
        await Expect(result).ToBeVisibleAsync();
        await Expect(suites).ToHaveCountAsync(500);
        await Expect(final.Locator("time")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        await CaptureAsync("transient-preserves-result");

        await refresh.PressAsync("Enter");
        try
        {
            await Expect(catalog).ToContainTextAsync(english ? "Evaluation suites are unavailable" : "無法存取評測組", new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-denial-kept-results");
            throw;
        }
        await Expect(suites).ToHaveCountAsync(0);
        await Expect(result).ToHaveCountAsync(0);
        var metrics = page.Locator(".evaluation-page-stack .metric-value-inline");
        await Expect(metrics.Nth(0)).ToHaveTextAsync("—");
        await Expect(metrics.Nth(1)).ToHaveTextAsync("—");
        await Expect(page.GetByText(english ? "No evaluation suites yet" : "尚未建立評測集", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(create).ToBeDisabledAsync();
        await CaptureAsync("denial-clears-results");

        await refresh.PressAsync("Enter");
        await Expect(suites).ToHaveCountAsync(500);
        await Expect(catalog).ToHaveCountAsync(0);
        await final.GetByRole(AriaRole.Button, new() { NameRegex = new("LOAD-SUITE-500") }).PressAsync("Enter");
        await Expect(detail).ToContainTextAsync("LOAD-SUITE-500");
        await Expect(result).ToHaveCountAsync(0);
        await Expect(create).ToBeEnabledAsync();
        var overflow = await page.Locator("html, main").EvaluateAllAsync<int[]>("elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
        await CaptureAsync("authorized-readback");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var language = english ? "en" : "zh-Hant";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"evaluation-catalog-{width}-{language}-{scene}.png") });
        }
    }

    [Theory]
    [InlineData(320, 700, true)]
    [InlineData(390, 844, false)]
    [InlineData(768, 1024, true)]
    [InlineData(1024, 768, false)]
    [InlineData(1440, 900, true)]
    public async Task Evaluation_500_should_keep_runs_with_their_suite_and_recover(int width, int height, bool english)
    {
        const string route = "/evaluation?domainLoad=evaluation&evaluationRunFixture=true";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport($"evaluation-recovery-{width}", width, height));
        var page = await context.NewPageAsync();
        if (english)
        {
            await LoginAndOpenAsync(page, "/preferences");
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
        }
        else
        {
            await LoginAndOpenAsync(page, route);
        }

        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        var suites = page.Locator(".evaluation-split-layout > section:first-child article");
        await Expect(suites).ToHaveCountAsync(500);
        var last = suites.Last;
        var lastName = last.GetByRole(AriaRole.Button, new() { NameRegex = new("LOAD-SUITE-500") });
        var lastRun = last.GetByRole(AriaRole.Button, new() { Name = english ? "Run" : "執行", Exact = true });
        var previousName = suites.Nth(498).GetByRole(AriaRole.Button, new() { NameRegex = new("LOAD-SUITE-499") });
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        var detail = page.Locator(".evaluation-split-layout .detail-panel");
        var suiteName = detail.Locator(".definition-grid dd").First;
        var error = detail.GetByRole(AriaRole.Alert);

        await lastRun.PressAsync("Enter");
        await Expect(lastRun).ToBeDisabledAsync();
        await Expect(detail.GetByRole(AriaRole.Status)).ToContainTextAsync(english ? "Running this evaluation suite" : "正在執行這個評測組");
        await Expect(detail.GetByText("合成案例 / Synthetic case", new() { Exact = true })).ToBeVisibleAsync();
        await previousName.PressAsync("Space");
        await Expect(suiteName).ToContainTextAsync("LOAD-SUITE-499");
        await refresh.ClickAsync();
        await Expect(lastRun).ToBeEnabledAsync();
        await Expect(suiteName).ToContainTextAsync("LOAD-SUITE-499");
        await Expect(detail.GetByText("EVAL-RESULT-1", new() { Exact = false })).ToHaveCountAsync(0);

        await lastName.PressAsync("Enter");
        try
        {
            await Expect(detail.GetByText("EVAL-RESULT-1", new() { Exact = false })).ToBeVisibleAsync(new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-result-lost");
            throw;
        }
        await CaptureAsync("previous-result");

        var runSelected = detail.GetByRole(AriaRole.Button, new() { Name = english ? "Run selected suite" : "執行目前評測組", Exact = true });
        await runSelected.ClickAsync();
        await Expect(error).ToContainTextAsync(english ? "Run evaluation failed" : "執行評測失敗");
        await Expect(error).ToContainTextAsync("503");
        await Expect(detail.GetByText("EVAL-RESULT-1", new() { Exact = false })).ToBeVisibleAsync();
        await CaptureAsync("retryable-error");

        await runSelected.ClickAsync();
        await Expect(error).ToHaveCountAsync(0);
        await Expect(detail.GetByText("EVAL-RESULT-3", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(detail.GetByText("EVAL-RESULT-1", new() { Exact = false })).ToHaveCountAsync(0);
        await Expect(last.Locator("time")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        await Expect(suites).ToHaveCountAsync(500);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);
        await CaptureAsync("recovered-result");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"evaluation-recovery-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
