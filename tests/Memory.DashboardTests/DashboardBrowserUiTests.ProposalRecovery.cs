using System.Globalization;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> ProposalPageRecoveryViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(ProposalPageRecoveryViewports))]
    public async Task Proposals_500_retries_the_requested_page_and_failed_filter(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("proposal-page-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/chatgpt-proposals?domainLoad=proposals&proposalRecovery=true&proposalPageRecovery=true", english);
        var rows = page.Locator(".chatgpt-proposal-card");
        var pagination = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "Proposal pagination" : "提案分頁", Exact = true });
        var pager = pagination.GetByRole(AriaRole.Status);
        var next = pagination.GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        var detail = page.GetByRole(AriaRole.Region, new() { Name = english ? "Review details" : "審核細節", Exact = true });
        var filter = page.GetByLabel(english ? "Status" : "狀態", new() { Exact = true });
        var apply = page.GetByRole(AriaRole.Button, new() { Name = english ? "Apply filters" : "套用", Exact = true });
        var alert = page.Locator(".chatgpt-proposals-page-stack > [role=alert]");
        var retry = alert.GetByRole(AriaRole.Button, new() { Name = english ? "Retry proposal list" : "重試讀取提案清單", Exact = true });
        var queue = page.Locator("#proposal-queue-heading");
        var approve = page.GetByTestId("proposal-approve");
        await filter.SelectOptionAsync("");
        await apply.PressAsync("Enter");
        await Expect(rows.First).ToContainTextAsync("LOAD-PROPOSAL-001");
        for (var index = 1; index <= 4; index++)
        {
            await Expect(pager).ToHaveTextAsync(english ? $"Page {index}" : $"第 {index} 頁");
            if (index < 4)
            {
                await Expect(next).ToBeEnabledAsync();
                await next.PressAsync("Enter");
            }
        }
        await SelectRowAsync(400);
        await Expect(detail).ToContainTextAsync("LOAD-PROPOSAL-400");
        await next.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync("503");
        try
        {
            await Expect(retry).ToBeFocusedAsync(new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-missing-retry");
            throw;
        }
        await Expect(detail).ToContainTextAsync("LOAD-PROPOSAL-400");
        await Expect(pager).ToHaveTextAsync(english ? "Page 4" : "第 4 頁");
        await Expect(approve).ToBeDisabledAsync();
        await CaptureAsync("page-failure");
        await page.Keyboard.PressAsync("Enter");
        await Expect(pager).ToHaveTextAsync(english ? "Page 5" : "第 5 頁");
        await Expect(queue).ToBeFocusedAsync();
        await SelectRowAsync(500);
        await Expect(detail).ToContainTextAsync("LOAD-PROPOSAL-500");
        await Expect(approve).ToBeEnabledAsync();
        await CaptureAsync("last-proposal-readback");

        await filter.SelectOptionAsync("Rejected");
        await apply.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync("503");
        await Expect(retry).ToBeFocusedAsync();
        await Expect(rows).ToHaveCountAsync(0);
        await Expect(detail).ToHaveCountAsync(0);
        await Expect(approve).ToHaveCountAsync(0);
        await Expect(page.Locator(".chatgpt-proposals-summary .metric-value-inline").First).ToHaveTextAsync("—");
        await Expect(page.GetByText(english ? "No ChatGPT proposals match these filters." : "目前沒有符合條件的 ChatGPT 提案。")).ToHaveCountAsync(0);
        await CaptureAsync("filter-failure");
        await filter.SelectOptionAsync("Applied");
        await Expect(alert.Locator(".proposal-retry-filters")).ToContainTextAsync(english ? "Rejected" : "已拒絕");
        await retry.PressAsync("Enter");
        await Expect(queue).ToBeFocusedAsync();
        await Expect(rows).ToHaveCountAsync(100);
        await Expect(rows.First).ToContainTextAsync("LOAD-PROPOSAL-001");
        await Expect(rows.First.Locator(".status-badge")).ToHaveTextAsync(english ? "Rejected" : "已拒絕");
        await Expect(filter).ToHaveValueAsync("Applied");
        await Expect(page.Locator(".proposal-applied-filters")).ToContainTextAsync(english ? "Rejected" : "已拒絕");
        var count = page.Locator(".proposal-queue-count");
        await Expect(count).ToHaveTextAsync("100");
        var countLines = await count.EvaluateAsync<int>("node => { const range = document.createRange(); range.selectNodeContents(node); return range.getClientRects().length; }");
        countLines.Should().Be(1);
        await Expect(approve).ToHaveCountAsync(0);
        await Expect(alert).ToHaveCountAsync(0);
        var overflow = await page.Locator("html, main").EvaluateAllAsync<int[]>("elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
        await CaptureAsync("filter-readback");

        await apply.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync("503");
        await Expect(retry).ToBeFocusedAsync();
        var empty = page.Locator("#proposal-empty-results");
        await Expect(empty).ToHaveCountAsync(0);
        await page.Keyboard.PressAsync("Enter");
        await Expect(empty).ToBeFocusedAsync();
        await Expect(empty).ToHaveTextAsync(english ? "No ChatGPT proposals match these filters." : "目前沒有符合條件的 ChatGPT 提案。");
        await Expect(page.Locator(".chatgpt-proposals-summary .metric-value-inline").First).ToHaveTextAsync("0");
        await CaptureAsync("confirmed-empty-readback");

        Task SelectRowAsync(int index) => rows.Filter(new() { HasText = $"LOAD-PROPOSAL-{index:000}" }).GetByRole(AriaRole.Button).PressAsync("Enter");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var language = english ? "en" : "zh-Hant";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"proposal-page-{width}-{language}-{scene}.png") });
        }
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    [InlineData(375, 812, false)]
    public async Task Proposals_500_read_back_the_original_after_an_uncertain_rejection(int width, int height, bool english)
    {
        var zone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var createdAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var expectedCreation = english ? "2026/11/30 14:00:00" : "2026/12/01 14:00:00";
        var expectedAfterReview = english ? "2026/11/30 14:01:00" : "2026/12/01 14:01:00";
        await using var context = await _fixture.CreateContextAsync(new("proposal-recovery", width, height), zone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/chatgpt-proposals?domainLoad=proposals&proposalRecovery=true", english);
        var feedback = page.Locator(".proposal-status-feedback");
        var liveFeedback = page.GetByRole(AriaRole.Status).And(feedback);
        await Expect(feedback).ToBeEmptyAsync();
        await Expect(liveFeedback).ToHaveCountAsync(1);
        // Retain a reference to the live region already present before the synthetic decision.
        await feedback.EvaluateAsync("node => { node.dataset.testOriginalStatus = 'true'; }");
        var pagination = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "Proposal pagination" : "提案分頁", Exact = true });
        var next = pagination.GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        var rows = page.Locator(".chatgpt-proposal-card");
        var filter = page.GetByLabel(english ? "Status" : "狀態", new() { Exact = true });
        await filter.SelectOptionAsync("");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Apply filters" : "套用", Exact = true }).PressAsync("Enter");
        await ReadInventoryPagesAsync(rows, next, "LOAD-PROPOSAL", 100);
        var detail = page.GetByRole(AriaRole.Region, new() { Name = english ? "Review details" : "審核細節", Exact = true });
        await rows.Last.GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(detail).ToContainTextAsync("LOAD-PROPOSAL-500");
        var timestamps = detail.Locator(".chatgpt-proposals-definition-grid time");
        await Expect(timestamps.First).ToHaveTextAsync(expectedCreation);
        await VerifyInstantAsync(timestamps.First, createdAt);
        await VerifyInstantAsync(timestamps.Last, createdAt.AddMinutes(-500));
        var approve = page.GetByTestId("proposal-approve");
        await page.GetByTestId("proposal-reject").PressAsync("Enter");
        const string rejected = "78980000-0000-0000-0000-000000000500";
        var pending = liveFeedback.GetByTestId("proposal-unconfirmed");
        await Expect(liveFeedback).ToHaveAttributeAsync("data-test-original-status", "true");
        await Expect(pending).ToContainTextAsync(rejected);
        await Expect(approve).ToHaveCountAsync(0);
        var readback = page.GetByTestId("proposal-readback");
        await readback.PressAsync("Enter");
        var error = page.GetByRole(AriaRole.Alert);
        await Expect(error).ToContainTextAsync(english ? "Could not check the original proposal" : "無法查詢原提案狀態");
        await Expect(approve).ToHaveCountAsync(0);
        await CaptureAsync("readback-unavailable");

        await readback.PressAsync("Enter");
        var receipt = liveFeedback.Locator(".inline-note");
        await Expect(liveFeedback).ToHaveAttributeAsync("data-test-original-status", "true");
        await Expect(receipt).ToContainTextAsync(rejected);
        await Expect(receipt).ToContainTextAsync(english ? "Rejected" : "已拒絕");
        await Expect(detail).ToContainTextAsync("LOAD-PROPOSAL-500");
        await Expect(timestamps.First).ToHaveTextAsync(expectedCreation);
        await Expect(timestamps.Last).ToHaveTextAsync(expectedAfterReview);
        await VerifyInstantAsync(timestamps.Last, createdAt.AddMinutes(1));
        await CaptureAsync("rejected-readback");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        await refresh.PressAsync("Enter");
        await Expect(error).ToContainTextAsync(english ? "could not be refreshed" : "刷新失敗");
        await Expect(receipt).ToContainTextAsync(rejected);
        await refresh.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        await rows.Filter(new() { HasText = "LOAD-PROPOSAL-498" }).GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(detail).ToContainTextAsync("LOAD-PROPOSAL-498");
        await Expect(approve).ToBeEnabledAsync();
        await approve.PressAsync("Enter");
        await Expect(receipt).ToContainTextAsync("78980000-0000-0000-0000-000000000498");
        await Expect(receipt).ToContainTextAsync(english ? "Written" : "已寫入");
        await Expect(error).ToContainTextAsync(english ? "could not be refreshed" : "刷新失敗");
        await Expect(detail).ToContainTextAsync("78981000-0000-0000-0000-000000000001");
        await CaptureAsync("approved-with-stale-queue");
        await refresh.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        await filter.SelectOptionAsync("Applied");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Apply filters" : "套用", Exact = true }).PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(detail).ToContainTextAsync("LOAD-PROPOSAL-498");
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);

        static async Task VerifyInstantAsync(ILocator time, DateTimeOffset expected)
        {
            var attribute = await time.GetAttributeAsync("datetime");
            DateTimeOffset.TryParseExact(attribute, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
                .Should().BeTrue();
            value.Should().Be(expected);
        }

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.Locator(".proposal-status-feedback .inline-note").First.ScrollIntoViewIfNeededAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"proposal-recovery-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
