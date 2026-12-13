using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> InboxPageRecoveryViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(InboxPageRecoveryViewports))]
    public async Task Inbox_500_retry_reads_the_failed_page_and_denial_clears_the_receipt(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("inbox-page-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/inbox?domainLoad=inbox&inboxDecisionFixture=true&inboxPageRecovery=true", english);
        var workspace = page.Locator(".inbox-split-layout");
        var rows = workspace.Locator("section:first-child .review-item-button");
        var pager = workspace.Locator("nav").GetByRole(AriaRole.Status);
        var next = workspace.GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        var detail = workspace.Locator(".detail-panel");
        var catalog = page.Locator(".inbox-page-stack > [role=alert]");
        var retry = catalog.GetByRole(AriaRole.Button, new() { Name = english ? "Retry reading this page" : "重試讀取這一頁", Exact = true });
        var accept = detail.GetByRole(AriaRole.Button, new() { Name = english ? "Accept and run" : "接受並執行", Exact = true });
        var receipt = workspace.Locator(".inbox-decision-receipt");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        var metrics = page.Locator(".inbox-page-stack .metric-grid");
        var counts = metrics.Locator(".metric-value-inline");
        const string lastJob = "78971000-0000-0000-0000-000000000500";
        await Expect(rows).ToHaveCountAsync(100);
        try
        {
            await Expect(metrics.Locator(".metric-label-inline")).ToHaveTextAsync(english
                ? ["Recommendations on this page", "Pending on this page", "Reindex on this page", "Source sync on this page"]
                : ["本頁建議", "本頁待處理", "本頁重新索引", "本頁來源同步"], new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-mislabeled-counts");
            throw;
        }
        await Expect(counts).ToHaveTextAsync(["100", "50", "100", "0"]);
        await CaptureAsync("page-counts");
        for (var index = 1; index <= 4; index++)
        {
            await Expect(pager).ToHaveTextAsync(english ? $"Page {index}" : $"第 {index} 頁");
            if (index < 4)
            {
                await Expect(next).ToBeEnabledAsync();
                await next.PressAsync("Enter");
            }
        }
        await rows.Filter(new() { HasText = "LOAD-SUGGESTION-400" }).PressAsync("Enter");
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
        await Expect(detail).ToContainTextAsync("LOAD-SUGGESTION-400");
        await Expect(counts).ToHaveTextAsync(["100", "50", "100", "0"]);
        await Expect(accept).ToBeDisabledAsync();
        await CaptureAsync("page-failure");
        await page.Keyboard.PressAsync("Enter");
        await Expect(pager).ToHaveTextAsync(english ? "Page 5" : "第 5 頁");
        await Expect(workspace.Locator("#inbox-list-title")).ToBeFocusedAsync();
        await Expect(counts).ToHaveTextAsync(["100", "50", "100", "0"]);
        await rows.Filter(new() { HasText = "LOAD-SUGGESTION-500" }).PressAsync("Enter");
        await Expect(detail).ToContainTextAsync("LOAD-SUGGESTION-500");
        await accept.PressAsync("Enter");
        await Expect(catalog).ToContainTextAsync("503");
        await Expect(receipt).ToContainTextAsync(lastJob);
        await Expect(accept).ToBeDisabledAsync();
        await CaptureAsync("post-with-stale-list");

        await refresh.PressAsync("Enter");
        await Expect(catalog).ToContainTextAsync(english ? "Recommendations are unavailable" : "無法存取治理建議");
        await Expect(rows).ToHaveCountAsync(0);
        await Expect(receipt).ToBeEmptyAsync();
        await Expect(detail).Not.ToContainTextAsync("LOAD-SUGGESTION-500");
        await Expect(accept).ToHaveCountAsync(0);
        await Expect(page.GetByText(english ? "No governance recommendations" : "目前沒有治理建議", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(counts).ToHaveTextAsync(["—", "—", "—", "—"]);
        await CaptureAsync("denial-clears-receipt");
        await refresh.PressAsync("Enter");
        await Expect(pager).ToHaveTextAsync(english ? "Page 1" : "第 1 頁");
        await Expect(rows.First).ToContainTextAsync("LOAD-SUGGESTION-500");
        await Expect(counts).ToHaveTextAsync(["100", "49", "100", "0"]);
        await Expect(catalog).ToHaveCountAsync(0);
        await Expect(receipt).ToBeEmptyAsync();
        await Expect(detail.Locator(".status-badge").First).ToHaveTextAsync(english ? "Executed" : "已執行");
        await Expect(accept).ToBeDisabledAsync();
        var overflow = await page.Locator("html, main").EvaluateAllAsync<int[]>("elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
        await CaptureAsync("first-page-after-recovery");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var language = english ? "en" : "zh-Hant";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"inbox-page-{width}-{language}-{scene}.png") });
        }
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Inbox_500_should_preserve_receipts_and_require_readback_before_retry(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("inbox-decision", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/inbox?domainLoad=inbox&inboxDecisionFixture=true", english);
        var rows = page.Locator(".inbox-split-layout > section:first-child .review-item-button");
        var next = page.GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        await ReadInventoryPagesAsync(rows, next, "LOAD-SUGGESTION", 100);
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        var detail = page.Locator(".inbox-split-layout .detail-panel");
        var accept = detail.GetByRole(AriaRole.Button, new() { Name = english ? "Accept and run" : "接受並執行", Exact = true });
        var dismiss = detail.GetByRole(AriaRole.Button, new() { Name = english ? "Dismiss" : "忽略", Exact = true });
        var final = rows.Filter(new() { HasText = "LOAD-SUGGESTION-500" });
        var previous = rows.Filter(new() { HasText = "LOAD-SUGGESTION-498" });
        var acceptedDuringFailure = rows.Filter(new() { HasText = "LOAD-SUGGESTION-496" });
        var receipt = page.Locator(".inbox-decision-receipt[role=status]");
        var catalogError = page.Locator(".inbox-page-stack > [role=alert]");
        var decisionError = page.Locator(".inbox-decision-error[role=alert]");
        var lastJob = "78971000-0000-0000-0000-000000000500";

        await final.PressAsync("Enter");
        await Expect(final).ToHaveAttributeAsync("aria-current", "true");
        await Expect(accept).ToBeEnabledAsync();
        await accept.PressAsync("Enter");
        await Expect(catalogError).ToContainTextAsync("503");
        try
        {
            await Expect(receipt).ToContainTextAsync(lastJob, new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-receipt-lost");
            throw;
        }
        await Expect(receipt).ToContainTextAsync("LOAD-SUGGESTION-500");
        await Expect(detail.Locator(".status-badge").First).ToHaveTextAsync(english ? "Executed" : "已執行");
        await CaptureAsync("stale-receipt");

        await previous.PressAsync("Space");
        await Expect(accept).ToBeDisabledAsync();
        await Expect(dismiss).ToBeDisabledAsync();
        await final.PressAsync("Space");
        await refresh.ClickAsync();
        await Expect(catalogError).ToHaveCountAsync(0);
        await Expect(final).ToHaveCountAsync(0);
        await Expect(detail.Locator(".status-badge").First).ToHaveTextAsync(english ? "Executed" : "已執行");
        await Expect(receipt).ToContainTextAsync(lastJob);

        await previous.PressAsync("Space");
        await accept.ClickAsync();
        await Expect(decisionError).ToContainTextAsync(english ? "Refresh to check the recommendation before trying again" : "請先重新整理確認建議狀態");
        await Expect(decisionError).ToContainTextAsync("503");
        await Expect(accept).ToBeDisabledAsync();
        await Expect(dismiss).ToBeDisabledAsync();
        await Expect(receipt).ToContainTextAsync(lastJob);
        await CaptureAsync("unconfirmed");

        await refresh.ClickAsync();
        await Expect(decisionError).ToHaveCountAsync(0);
        await Expect(accept).ToBeEnabledAsync();
        await accept.ClickAsync();
        await Expect(receipt).ToContainTextAsync("78971000-0000-0000-0000-000000000498");
        await Expect(detail.Locator(".status-badge").First).ToHaveTextAsync(english ? "Executed" : "已執行");
        await Expect(detail.Locator("time").Last).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);
        await CaptureAsync("recovered");

        await acceptedDuringFailure.PressAsync("Enter");
        await accept.ClickAsync();
        await Expect(decisionError).ToContainTextAsync("503");
        await refresh.ClickAsync();
        await Expect(detail.Locator(".status-badge").First).ToHaveTextAsync(english ? "Accepted" : "已接受");
        await Expect(decisionError).ToContainTextAsync(english ? "Check background jobs for the outcome" : "執行結果尚未確認。請查看背景工作");
        await Expect(accept).ToBeDisabledAsync();
        await Expect(dismiss).ToBeDisabledAsync();
        await Expect(receipt).ToContainTextAsync("78971000-0000-0000-0000-000000000498");
        await CaptureAsync("accepted-without-receipt");

        var previousPage = page.GetByRole(AriaRole.Button, new() { Name = english ? "Previous page" : "上一頁", Exact = true });
        var pageNumber = page.Locator(".inbox-split-layout nav").GetByRole(AriaRole.Status);
        for (var index = 4; index >= 1; index--)
        {
            await previousPage.PressAsync("Enter");
            await Expect(pageNumber).ToHaveTextAsync(english ? $"Page {index}" : $"第 {index} 頁");
        }
        await Expect(rows).ToHaveCountAsync(100);
        await Expect(final).ToBeVisibleAsync();
        await Expect(previous).ToBeVisibleAsync();
        await final.PressAsync("Enter");
        await Expect(detail.Locator(".definition-grid dd").First).ToContainTextAsync("LOAD-SUGGESTION-500");
        await Expect(detail.Locator(".status-badge").First).ToHaveTextAsync(english ? "Executed" : "已執行");
        await CaptureAsync("first-page-readback");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"inbox-decision-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
