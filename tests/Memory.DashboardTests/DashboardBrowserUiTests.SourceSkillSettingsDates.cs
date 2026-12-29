using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Source_successful_sync_dates_and_secret_availability_survive_the_same_selection_reload(
        int width, int height, bool english)
    {
        const string path = "/sources?sourceLoad=500&sourceDateProjection=true";
        var zone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var fixtureInstant = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var failedRunInstant = new DateTimeOffset(2026, 12, 2, 0, 5, 0, TimeSpan.Zero);
        await using var context = await _fixture.CreateContextAsync(new("source-successful-sync-dates", width, height), zone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, path, english);

        var rows = page.Locator(".sources-list-scroll article");
        var selection = rows.Last.GetByRole(AriaRole.Button, new() { NameRegex = new("^LOAD-SOURCE-500 ") });
        var noSuccess = rows.Nth(498).GetByRole(AriaRole.Button, new() { NameRegex = new("^LOAD-SOURCE-499 ") });
        var details = page.Locator(".sources-split-layout .detail-panel");
        var lastSuccess = details.GetByText(Label("最近一次成功同步", "Last successful sync"), new() { Exact = true }).Locator("..");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = Label("重新整理", "Refresh"), Exact = true });
        await Expect(rows).ToHaveCountAsync(500);
        await selection.PressAsync("Enter");
        await Expect(selection).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(details.Locator(".code-block")).ToContainTextAsync("LOAD-SOURCE-DETAIL-500");
        var secretStatus = details.Locator(".sources-detail-strip .status-badge").Last;
        await Expect(secretStatus).ToHaveTextAsync(Label("已設定機密", "Secret configured"));
        await Expect(lastSuccess).ToContainTextAsync(Label("最近一次成功同步", "Last successful sync"));
        await AssertFixtureTimeAsync(lastSuccess.Locator("time"), fixtureInstant, zone);
        await AssertFixtureTimeAsync(rows.Last.Locator(".stack-item-meta time"), fixtureInstant, zone);
        await AssertFixtureTimeAsync(details.GetByText(Label("建立時間", "Created"), new() { Exact = true }).Locator("../dd/time"),
            fixtureInstant.AddMinutes(-500), zone);
        var updated = details.GetByText(Label("最近更新", "Last updated"), new() { Exact = true }).Locator("../dd/time");
        await AssertFixtureTimeAsync(updated, fixtureInstant, zone);

        await refresh.PressAsync("Enter");
        await Expect(selection).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(details.Locator(".code-block")).ToContainTextAsync("LOAD-SOURCE-DETAIL-500");
        // The read after refresh returns a different updated value. It must not merely retain the previous DOM.
        await AssertFixtureTimeAsync(updated, fixtureInstant.AddHours(2), zone);
        await AssertFixtureTimeAsync(lastSuccess.Locator("time"), fixtureInstant, zone);
        await Expect(details.GetByText(Label("最近同步紀錄", "Recent sync runs"), new() { Exact = true })).ToBeVisibleAsync();
        var failedRun = details.Locator(".stack-list .stack-item-title");
        await Expect(failedRun).ToContainTextAsync(Label("失敗", "Failed"));
        await AssertFixtureTimeAsync(failedRun.Locator("time"), failedRunInstant, zone);
        await lastSuccess.ScrollIntoViewIfNeededAsync();
        await page.ScreenshotAsync(new()
        {
            Path = Path.Combine(_fixture.ArtifactDirectory, $"source-successful-sync-dates-{width}.png")
        });

        await noSuccess.PressAsync("Enter");
        await Expect(noSuccess).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(details.Locator(".code-block")).ToContainTextAsync("LOAD-SOURCE-DETAIL-499");
        await Expect(lastSuccess.Locator("dd")).ToHaveTextAsync(Label("沒有成功同步紀錄", "No successful sync"));
        await Expect(lastSuccess.Locator("time")).ToHaveCountAsync(0);
        await Expect(secretStatus).ToHaveTextAsync(Label("未設定機密", "No secret configured"));
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));

        string Label(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Skills_calendar_day_and_index_timestamp_follow_different_display_contracts(
        int width, int height, bool english)
    {
        var zone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var indexInstant = DateTimeOffset.UnixEpoch.AddDays(20_000);
        await using var context = await _fixture.CreateContextAsync(new("skills-date-projection", width, height), zone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/skills?skillDateProjection=true&skillIndexFixture=read-only", english);
        var calendar = page.GetByText(Label("每日遙測趨勢", "Daily telemetry trend"), new() { Exact = true }).Locator("xpath=following-sibling::div[1]");
        var activeTime = page.GetByText(Label("搜尋索引版本", "Search index generations"), new() { Exact = true })
            .Locator("xpath=ancestor::section[1]").Locator("table tbody time");
        await VerifyDatesAsync();
        // Both locale selections and the underlying calendar/timestamp remain after a full page load.
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Label("zh-Hant", "en"));
        await VerifyDatesAsync();
        await activeTime.ScrollIntoViewIfNeededAsync();
        await page.ScreenshotAsync(new()
        {
            Path = Path.Combine(_fixture.ArtifactDirectory, $"skills-date-projection-{width}.png")
        });

        async Task VerifyDatesAsync()
        {
            await Expect(calendar.GetByRole(AriaRole.Columnheader, new() { Name = Label("日期", "Date"), Exact = true })).ToBeVisibleAsync();
            await Expect(calendar.Locator("tbody tr td").First).ToHaveTextAsync("2026/12/01");
            await AssertFixtureTimeAsync(activeTime, indexInstant, zone);
        }

        string Label(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Settings_build_timestamp_is_localized_without_changing_its_source_instant(
        int width, int height, bool english)
    {
        var instant = new DateTimeOffset(2026, 4, 13, 2, 15, 0, TimeSpan.Zero);
        var zone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        await using var context = await _fixture.CreateContextAsync(new("settings-build-time", width, height), zone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/settings?uiProfile=dense", english);
        var buildTime = page.Locator(".settings-info-panel")
            .GetByText(english ? "Build time" : "建置時間", new() { Exact = true }).Locator("../dd/time");
        await AssertFixtureTimeAsync(buildTime, instant, zone);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await AssertFixtureTimeAsync(buildTime, instant, zone);
    }

    private static async Task AssertFixtureTimeAsync(ILocator time, DateTimeOffset instant, string zone)
    {
        await Expect(time).ToHaveAttributeAsync("datetime", instant.ToString("O", CultureInfo.InvariantCulture));
        await Expect(time).ToHaveTextAsync(TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(zone))
            .ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture));
    }
}
