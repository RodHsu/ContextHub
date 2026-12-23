using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Jobs_retries_the_failed_page_without_losing_the_last_confirmed_job(int width, int height, bool english)
    {
        var zone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        await using var context = await _fixture.CreateContextAsync(new("jobs-page-retry", width, height), zone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/jobs?inventoryLoad=true&jobsPageRecovery=true", english);
        var rows = page.GetByRole(AriaRole.Region, new() { Name = Text("背景工作清單", "Background job list"), Exact = true }).Locator("tbody tr");
        var detail = page.GetByRole(AriaRole.Region, new() { Name = Text("工作細節", "Job details"), Exact = true });
        var detailId = detail.Locator(".job-detail-id");
        var next = page.GetByRole(AriaRole.Button, new() { Name = Text("下一頁工作", "Next jobs page"), Exact = true });
        var pager = page.GetByRole(AriaRole.Navigation, new() { Name = Text("工作分頁", "Job pagination"), Exact = true });
        var alert = page.GetByRole(AriaRole.Alert).Filter(new() { HasText = "503" });
        await Expect(page.Locator(".jobs-list-panel .panel-title")).ToContainTextAsync("500");
        await Expect(rows).ToHaveCountAsync(25);
        await Expect(rows.First).ToContainTextAsync("LOAD-JOB-001");
        await rows.Last.GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(detailId).ToHaveTextAsync("78710000-0000-0000-0000-000000000025");
        await next.PressAsync("Enter");
        await Expect(alert).ToBeVisibleAsync();
        await Expect(pager).ToContainTextAsync(Text("第 1 頁，共 20 頁", "Page 1 of 20"));
        await Expect(rows.First).ToContainTextAsync("LOAD-JOB-001");
        await Expect(detailId).ToHaveTextAsync("78710000-0000-0000-0000-000000000025");

        var retry = page.GetByRole(AriaRole.Button, new() { Name = Text("重試第 2 頁", "Retry page 2"), Exact = true });
        await Expect(retry).ToBeVisibleAsync();
        await retry.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(pager).ToContainTextAsync(Text("第 2 頁，共 20 頁", "Page 2 of 20"));
        await Expect(rows).ToHaveCountAsync(25);
        await Expect(rows.First).ToContainTextAsync("LOAD-JOB-026");
        await Expect(rows.Last).ToContainTextAsync("LOAD-JOB-050");
        await Expect(detailId).ToHaveTextAsync("78710000-0000-0000-0000-000000000026");
        await Expect(detail.Locator(".code-block")).ToContainTextAsync(@"""firstSuccessfulPage2Read"":2");
        const string createdDateUtc = "2026-12-04T07:54:00.0000000+00:00";
        var expectedUtc = DateTimeOffset.ParseExact(createdDateUtc, "O", CultureInfo.InvariantCulture);
        var localized = TimeZoneInfo.ConvertTime(expectedUtc, TimeZoneInfo.FindSystemTimeZoneById(zone))
            .ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
        var tableTime = rows.First.Locator("time");
        var detailTime = detail.Locator("time");
        foreach (var time in new[] { tableTime, detailTime })
        {
            await Expect(time).ToHaveCountAsync(1);
            await Expect(time).ToHaveAttributeAsync("datetime", createdDateUtc);
            await Expect(time).ToHaveTextAsync(localized);
        }
        await Expect(retry).ToHaveCountAsync(0);
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = Text("重新整理工作清單", "Refresh jobs"), Exact = true });
        await Expect(refresh).ToBeVisibleAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
        await pager.ScrollIntoViewIfNeededAsync();
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"jobs-page-retry-{width}.png") });

        string Text(string zh, string en) => english ? en : zh;
    }
}
