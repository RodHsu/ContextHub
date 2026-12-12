using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> JobFilterViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(JobFilterViewports))]
    public async Task Jobs_500_filters_distinguish_loaded_empty_from_failed_reads_and_name_rows(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("jobs-filters", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/jobs?inventoryLoad=true&jobsFilterRecovery=true", english);
        var list = page.Locator(".jobs-list-panel");
        var region = page.GetByRole(AriaRole.Region, new() { Name = english ? "Background job list" : "背景工作清單", Exact = true });
        var rows = region.Locator("tbody tr");
        var status = page.GetByRole(AriaRole.Combobox, new() { Name = english ? "Job status" : "工作狀態", Exact = true });
        var type = page.GetByRole(AriaRole.Combobox, new() { Name = english ? "Job type" : "工作類型", Exact = true });
        var apply = page.GetByRole(AriaRole.Button, new() { Name = english ? "Search" : "查詢", Exact = true });
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh jobs" : "重新整理工作清單", Exact = true });
        var detail = page.GetByRole(AriaRole.Region, new() { Name = english ? "Job details" : "工作細節", Exact = true });
        var empty = list.GetByRole(AriaRole.Status).Filter(new() { HasText = english ? "No jobs match the current filters" : "沒有符合目前篩選條件的工作" });
        var failure = page.GetByRole(AriaRole.Alert).Filter(new() { HasText = "503" });
        await Expect(list.Locator(".panel-title")).ToContainTextAsync("500");
        await status.SelectOptionAsync("Failed");
        await apply.PressAsync("Enter");
        await Expect(failure).ToBeVisibleAsync();
        await Expect(empty).ToHaveCountAsync(0);
        await Expect(region).ToHaveCountAsync(0);
        await CaptureAsync("filter-read-failure");

        await refresh.PressAsync("Enter");
        try
        {
            await Expect(empty).ToBeVisibleAsync(new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-empty-table");
            throw;
        }
        await Expect(failure).ToHaveCountAsync(0);
        await Expect(list.Locator(".panel-title")).ToContainTextAsync("(0)");
        await Expect(region).ToHaveCountAsync(0);
        await Expect(detail.GetByRole(AriaRole.Button, new() { Name = english ? "Copy JSON" : "複製 JSON" })).ToHaveCountAsync(0);
        await CaptureAsync("confirmed-empty");

        await refresh.PressAsync("Enter");
        await Expect(failure).ToBeVisibleAsync();
        await Expect(empty).ToHaveCountAsync(0);
        await Expect(region).ToHaveCountAsync(0);
        await Expect(list.Locator(".panel-title")).ToContainTextAsync("(—)");
        await refresh.PressAsync("Enter");
        await Expect(failure).ToHaveCountAsync(0);
        await Expect(empty).ToBeVisibleAsync();

        await status.SelectOptionAsync("Pending");
        await type.SelectOptionAsync("Reindex");
        await apply.PressAsync("Enter");
        await Expect(list.Locator(".panel-title")).ToContainTextAsync("250");
        await Expect(rows).ToHaveCountAsync(25);
        var actions = rows.GetByRole(AriaRole.Button);
        var names = await actions.EvaluateAllAsync<string[]>("buttons => buttons.map(button => button.getAttribute('aria-label'))");
        names.Distinct().Should().HaveCount(25);
        const string selected = "78710000-0000-0000-0000-000000000049";
        await Expect(actions.Last).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex(selected + "$"));
        await actions.Last.PressAsync("Enter");
        await Expect(actions.Last).ToHaveAttributeAsync("aria-current", "true");
        await Expect(detail.Locator(".job-detail-id")).ToHaveTextAsync(selected);
        await Expect(detail).ToContainTextAsync("LOAD-JOB-049");
        await CaptureAsync("filtered-detail");

        await status.SelectOptionAsync("");
        await type.SelectOptionAsync("");
        await apply.PressAsync("Enter");
        await Expect(list.Locator(".panel-title")).ToContainTextAsync("500");
        await Expect(empty).ToHaveCountAsync(0);
        var overflows = await page.Locator("html, main").EvaluateAllAsync<int[]>(
            "elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        overflows.Should().OnlyContain(value => value >= 0 && value <= 1);

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await list.Locator(".panel-title").ScrollIntoViewIfNeededAsync();
            var filename = $"jobs-filters-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, filename) });
        }
    }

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
