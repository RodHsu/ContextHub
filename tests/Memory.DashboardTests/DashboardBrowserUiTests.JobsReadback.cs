using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Jobs_500_should_keep_reindex_receipt_and_read_the_exact_job(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("jobs-readback", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/jobs?inventoryLoad=true&jobsReadbackFixture=true", english);
        var region = page.GetByRole(AriaRole.Region, new() { Name = english ? "Background job list" : "背景工作清單" });
        var rows = region.Locator("tbody tr");
        var next = page.GetByRole(AriaRole.Button, new() { Name = english ? "Next jobs page" : "下一頁工作", Exact = true });
        await ReadInventoryPagesAsync(rows, next, "LOAD-JOB", 25);
        await rows.Last.GetByRole(AriaRole.Button).PressAsync("Enter");

        const string selected = "78710000-0000-0000-0000-000000000500";
        const string queued = "78711000-0000-0000-0000-000000000001";
        var pagination = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "Job pagination" : "工作分頁", Exact = true });
        var detailId = page.Locator(".job-detail-id");
        var queue = page.GetByRole(AriaRole.Button, new() { Name = english ? "Queue" : "排入佇列", Exact = true });
        var receipt = page.Locator(".jobs-reindex-receipt[role=status]");
        var readback = page.GetByRole(AriaRole.Button, new() { Name = english ? "Check queued job" : "查詢已排程工作", Exact = true });
        var readError = page.Locator(".jobs-reindex-read-error[role=alert]");
        var listError = page.GetByRole(AriaRole.Alert).Filter(new() { HasText = english ? "Job queue could not be refreshed" : "工作佇列 刷新失敗" });
        await Expect(detailId).ToHaveTextAsync(selected);
        await page.GetByLabel(english ? "Memory item ID" : "記憶項目識別碼", new() { Exact = true }).FillAsync(selected);
        await queue.PressAsync("Enter");
        await Expect(listError).ToContainTextAsync("503");
        try
        {
            await Expect(receipt).ToContainTextAsync(queued, new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-receipt");
            throw;
        }
        await Expect(detailId).ToHaveTextAsync(selected);
        await Expect(pagination).ToContainTextAsync(english ? "Page 20 of 20" : "第 20 頁，共 20 頁");
        await CaptureAsync("receipt-with-stale-list");

        await readback.PressAsync("Enter");
        await Expect(readError).ToContainTextAsync("503");
        await Expect(receipt).ToContainTextAsync(queued);
        await Expect(listError).ToContainTextAsync("503");
        await CaptureAsync("readback-error");
        await readback.ClickAsync();
        await Expect(readError).ToHaveCountAsync(0);
        await Expect(receipt).ToContainTextAsync(english ? "Completed" : "已完成");
        await Expect(receipt.Locator("time")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        await Expect(detailId).ToHaveTextAsync(selected);

        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh jobs" : "重新整理工作清單", Exact = true }).PressAsync("Enter");
        await Expect(listError).ToHaveCountAsync(0);
        await Expect(pagination).ToContainTextAsync(english ? "Page 20 of 21" : "第 20 頁，共 21 頁");
        await next.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(1);
        await rows.Last.GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(detailId).ToHaveTextAsync(selected);
        await Expect(receipt).ToContainTextAsync(queued);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);
        await CaptureAsync("list-recovered");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"jobs-readback-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
