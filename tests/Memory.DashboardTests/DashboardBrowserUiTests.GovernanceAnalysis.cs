using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> GovernancePageRecoveryViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(GovernancePageRecoveryViewports))]
    public async Task Governance_500_retry_reads_the_failed_page_and_denial_clears_the_view(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("governance-page", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/governance?domainLoad=governance&governancePageRecovery=true", english);
        var workspace = page.Locator(".governance-split-layout");
        var rows = workspace.Locator("section:first-child .review-item-button");
        var detail = workspace.Locator(".detail-panel");
        var catalog = page.Locator(".governance-page-stack > .governance-catalog-error");
        var pager = workspace.Locator("nav").GetByRole(AriaRole.Status);
        var next = workspace.GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        var analyze = page.GetByRole(AriaRole.Button, new() { Name = english ? "Run governance analysis" : "執行治理分析", Exact = true }).First;
        var analysisTime = workspace.Locator(".governance-analysis-status time");
        var retry = catalog.GetByRole(AriaRole.Button, new() { Name = english ? "Retry reading this page" : "重試讀取這一頁", Exact = true });
        await Expect(rows.First).ToContainTextAsync("LOAD-FINDING-001");
        await analyze.PressAsync("Enter");
        await Expect(analysisTime).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        for (var index = 1; index <= 4; index++)
        {
            await Expect(pager).ToHaveTextAsync(english ? $"Page {index}" : $"第 {index} 頁");
            if (index < 4)
            {
                await Expect(next).ToBeEnabledAsync();
                await next.PressAsync("Enter");
            }
        }
        await rows.Filter(new() { HasText = "LOAD-FINDING-400" }).PressAsync("Enter");
        await next.PressAsync("Enter");
        await Expect(catalog).ToContainTextAsync("503");
        try
        {
            await Expect(retry).ToBeFocusedAsync(new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-missing-page-retry");
            throw;
        }
        await Expect(pager).ToHaveTextAsync(english ? "Page 4" : "第 4 頁");
        await Expect(detail).ToContainTextAsync("LOAD-FINDING-400");
        await Expect(analysisTime).ToBeVisibleAsync();
        await Expect(detail.GetByRole(AriaRole.Button, new() { Name = english ? "Accept" : "接受", Exact = true })).ToBeDisabledAsync();
        await CaptureAsync("page-failure");
        await page.Keyboard.PressAsync("Enter");
        await Expect(pager).ToHaveTextAsync(english ? "Page 5" : "第 5 頁");
        await Expect(workspace.Locator("#governance-findings-title")).ToBeFocusedAsync();
        var final = rows.Filter(new() { HasText = "LOAD-FINDING-500" });
        await final.PressAsync("Enter");
        await Expect(detail).ToContainTextAsync("LOAD-FINDING-500");
        await CaptureAsync("last-detail-readback");

        await refresh.PressAsync("Enter");
        await Expect(catalog).ToContainTextAsync(english ? "Findings are unavailable" : "無法存取治理清單");
        await Expect(rows).ToHaveCountAsync(0);
        await Expect(detail).Not.ToContainTextAsync("LOAD-FINDING-500");
        await Expect(analysisTime).ToHaveCountAsync(0);
        await Expect(analyze).ToBeDisabledAsync();
        await Expect(workspace.GetByText(english ? "No governance findings yet" : "尚未產生治理項目", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(retry).ToHaveCountAsync(0);
        await CaptureAsync("denial-clears-view");
        await refresh.PressAsync("Enter");
        await Expect(rows.First).ToContainTextAsync("LOAD-FINDING-001");
        await Expect(catalog).ToHaveCountAsync(0);
        var overflow = await page.Locator("html, main").EvaluateAllAsync<int[]>("elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        overflow.Should().OnlyContain(value => value >= 0 && value <= 1);

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var language = english ? "en" : "zh-Hant";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"governance-page-{width}-{language}-{scene}.png") });
        }
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Governance_500_should_recover_analysis_and_keep_finding_readback(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("governance-analysis", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/governance?domainLoad=governance&governanceAnalysisFixture=true", english);
        var rows = page.Locator(".governance-split-layout > section:first-child .review-item-button");
        var next = page.GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        await ReadInventoryPagesAsync(rows, next, "LOAD-FINDING", 100);
        var analyze = page.GetByRole(AriaRole.Button, new() { Name = english ? "Run governance analysis" : "執行治理分析", Exact = true });
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        var detail = page.Locator(".governance-split-layout .detail-panel");
        var accept = detail.GetByRole(AriaRole.Button, new() { Name = english ? "Accept" : "接受", Exact = true });
        var dismiss = detail.GetByRole(AriaRole.Button, new() { Name = english ? "Dismiss" : "忽略", Exact = true });
        var final = rows.Filter(new() { HasText = "LOAD-FINDING-500" });
        var previous = rows.Filter(new() { HasText = "LOAD-FINDING-498" });
        var receipt = page.Locator(".governance-finding-receipt[role=status]");
        var analysisStatus = page.Locator(".governance-analysis-status[role=status]");
        var analysisError = page.Locator(".governance-analysis-error[role=alert]");
        var catalog = page.Locator(".governance-page-stack > .governance-catalog-error");
        var decisionError = page.Locator(".governance-decision-error[role=alert]");

        await final.PressAsync("Enter");
        await analyze.PressAsync("Enter");
        try
        {
            await Expect(analysisError).ToContainTextAsync("503", new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-analysis-feedback");
            throw;
        }
        await Expect(analysisError).ToContainTextAsync(english ? "Run governance analysis failed" : "執行治理分析失敗");
        await Expect(final).ToHaveAttributeAsync("aria-current", "true");
        await CaptureAsync("analysis-error");

        await analyze.ClickAsync();
        await Expect(analysisError).ToHaveCountAsync(0);
        await Expect(analysisStatus).ToContainTextAsync(english ? "250 open findings" : "250 筆待處理項目");
        await Expect(analysisStatus).ToContainTextAsync(english ? "7 pending recommendations" : "7 筆待處理建議");
        await Expect(analysisStatus.Locator("time")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        await Expect(catalog).ToContainTextAsync("503");
        await Expect(accept).ToBeDisabledAsync();
        await CaptureAsync("analysis-confirmed-with-stale-catalog");
        await refresh.ClickAsync();
        await Expect(catalog).ToHaveCountAsync(0);
        await Expect(analysisStatus).ToContainTextAsync("250");
        await Expect(final).ToHaveAttributeAsync("aria-current", "true");

        await accept.ClickAsync();
        await Expect(catalog).ToContainTextAsync("503");
        await Expect(receipt).ToContainTextAsync("LOAD-FINDING-500");
        await Expect(detail.Locator(".status-badge").First).ToHaveTextAsync(english ? "Accepted" : "已接受");
        await CaptureAsync("confirmed-with-stale-catalog");
        await previous.PressAsync("Space");
        await Expect(accept).ToBeDisabledAsync();
        await Expect(dismiss).ToBeDisabledAsync();
        await final.PressAsync("Space");
        await refresh.ClickAsync();
        await Expect(catalog).ToHaveCountAsync(0);
        await Expect(final).ToHaveCountAsync(0);
        await Expect(detail.Locator(".definition-grid dd").First).ToContainTextAsync("LOAD-FINDING-500");
        await Expect(accept).ToBeDisabledAsync();

        await previous.PressAsync("Enter");
        await accept.ClickAsync();
        await Expect(decisionError).ToContainTextAsync("503");
        await Expect(dismiss).ToBeDisabledAsync();
        await refresh.ClickAsync();
        await Expect(decisionError).ToHaveCountAsync(0);
        await Expect(detail.Locator(".status-badge").First).ToHaveTextAsync(english ? "Accepted" : "已接受");
        await Expect(accept).ToBeDisabledAsync();
        await Expect(dismiss).ToBeDisabledAsync();
        await CaptureAsync("unconfirmed-reconciled");

        var prev = page.GetByRole(AriaRole.Button, new() { Name = english ? "Previous page" : "上一頁", Exact = true });
        var pageNumber = page.Locator(".governance-split-layout nav").GetByRole(AriaRole.Status);
        for (var index = 4; index >= 1; index--)
        {
            await prev.PressAsync("Enter");
            await Expect(pageNumber).ToHaveTextAsync(english ? $"Page {index}" : $"第 {index} 頁");
        }
        await Expect(rows).ToHaveCountAsync(100);
        await final.PressAsync("Enter");
        await Expect(final).ToHaveAttributeAsync("aria-current", "true");
        await Expect(detail.Locator(".status-badge").First).ToHaveTextAsync(english ? "Accepted" : "已接受");
        await Expect(analysisStatus).ToContainTextAsync("250");
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);
        await CaptureAsync("first-page-readback");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"governance-analysis-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
