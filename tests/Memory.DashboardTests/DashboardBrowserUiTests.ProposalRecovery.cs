using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Proposals_500_read_back_the_original_after_an_uncertain_rejection(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("proposal-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/chatgpt-proposals?domainLoad=proposals&proposalRecovery=true", english);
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
        var approve = page.GetByTestId("proposal-approve");
        await page.GetByTestId("proposal-reject").PressAsync("Enter");
        const string rejected = "78980000-0000-0000-0000-000000000500";
        var pending = page.GetByTestId("proposal-unconfirmed");
        await Expect(pending).ToContainTextAsync(rejected);
        await Expect(approve).ToHaveCountAsync(0);
        var readback = page.GetByTestId("proposal-readback");
        await readback.PressAsync("Enter");
        var error = page.GetByRole(AriaRole.Alert);
        await Expect(error).ToContainTextAsync(english ? "Could not check the original proposal" : "無法查詢原提案狀態");
        await Expect(approve).ToHaveCountAsync(0);
        await CaptureAsync("readback-unavailable");

        await readback.PressAsync("Enter");
        var receipt = page.Locator(".proposal-status-feedback .inline-note");
        await Expect(receipt).ToContainTextAsync(rejected);
        await Expect(receipt).ToContainTextAsync(english ? "Rejected" : "已拒絕");
        await Expect(detail).ToContainTextAsync("LOAD-PROPOSAL-500");
        await CaptureAsync("rejected-readback");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        await refresh.PressAsync("Enter");
        await Expect(error).ToContainTextAsync(english ? "could not be refreshed" : "刷新失敗");
        await Expect(receipt).ToContainTextAsync(rejected);
        await refresh.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        await rows.Filter(new() { HasText = "LOAD-PROPOSAL-498" }).GetByRole(AriaRole.Button).PressAsync("Enter");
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

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.Locator(".proposal-status-feedback .inline-note").First.ScrollIntoViewIfNeededAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"proposal-recovery-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
