using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Logs_500_retries_the_selected_id_and_keeps_unsubmitted_filters_out_of_polling(int width, int height, bool english)
    {
        var timeZone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var expectedDay = english ? "2026-11-30" : "2026-12-01";
        await using var context = await _fixture.CreateContextAsync(new("log-readback", width, height), timeZone);
        await context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/logs?logLoad=500&logReadback=true", english);
        var entries = page.Locator(".logs-select-button");
        var keyword = page.GetByLabel(english ? "Keyword" : "關鍵字", new() { Exact = true });
        var detail = page.GetByRole(AriaRole.Region, new() { Name = english ? "Log details" : "日誌細節", Exact = true });
        var detailError = detail.GetByRole(AriaRole.Alert);
        var copy = detail.GetByRole(AriaRole.Button, new() { Name = english ? "Copy JSON" : "複製 JSON", Exact = true });
        var retry = detail.GetByRole(AriaRole.Button, new() { Name = english ? "Retry log details" : "重試讀取日誌細節", Exact = true });
        var search = page.GetByRole(AriaRole.Button, new() { Name = english ? "Search" : "查詢", Exact = true });
        await Expect(entries).ToHaveCountAsync(50);
        await entries.First.PressAsync("Enter");
        await Expect(detail).ToContainTextAsync("LOAD-DETAIL-001");
        await keyword.FillAsync("LOAD-LOG-500");
        await keyword.PressAsync("Tab");
        await search.PressAsync("Enter");
        await Expect(entries).ToHaveCountAsync(1);
        await Expect(entries.First).ToContainTextAsync("LOAD-LOG-500");
        await entries.First.PressAsync("Enter");
        try
        {
            await Expect(detailError).ToContainTextAsync("503", new() { Timeout = 2_500 });
        }
        catch
        {
            await SaveLogLoadScreenshotAsync(page, $"log-readback-{width}-{(english ? "en" : "zh-Hant")}-baseline");
            throw;
        }
        await Expect(detail).Not.ToContainTextAsync("LOAD-DETAIL-001");
        await Expect(copy).ToHaveCountAsync(0);
        await Expect(retry).ToBeEnabledAsync();
        await CaptureAsync("detail-failure");
        await Expect(entries).ToHaveCountAsync(0, new() { Timeout = 15_000 });
        await Expect(detailError).ToContainTextAsync("503");
        await Expect(retry).ToBeEnabledAsync();
        await retry.PressAsync("Enter");
        await Expect(detailError).ToHaveCountAsync(0);
        await Expect(detail).ToContainTextAsync("LOAD-DETAIL-500");
        await Expect(copy).ToBeEnabledAsync();
        await Expect(detail.Locator("time")).ToHaveTextAsync($"{expectedDay.Replace('-', '/')} 05:40:00");
        await copy.PressAsync("Enter");
        await page.WaitForFunctionAsync("async () => (await navigator.clipboard.readText()).includes('LOAD-DETAIL-500')");
        using (var copied = System.Text.Json.JsonDocument.Parse(await page.EvaluateAsync<string>("navigator.clipboard.readText()")))
        {
            copied.RootElement.GetProperty("id").GetInt64().Should().Be(7853500);
            copied.RootElement.GetProperty("payload").GetProperty("label").GetString().Should().Be("LOAD-DETAIL-500");
            copied.RootElement.GetProperty("createdAt").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 11, 30, 15, 40, 0, TimeSpan.Zero));
        }

        var refreshedAt = page.Locator(".refresh-status-time time");
        var beforePoll = await refreshedAt.GetAttributeAsync("data-local-iso");
        beforePoll.Should().NotBeNullOrEmpty();
        await keyword.FillAsync("NO-LOG-MATCH");
        await keyword.PressAsync("Tab");
        await Expect(refreshedAt).Not.ToHaveAttributeAsync("data-local-iso", beforePoll!, new() { Timeout = 15_000 });
        await Expect(entries).ToHaveCountAsync(1);
        await Expect(entries.First).ToContainTextAsync("LOAD-LOG-500");
        await Expect(keyword).ToHaveValueAsync("NO-LOG-MATCH");
        await Expect(detail).ToContainTextAsync("LOAD-DETAIL-500");
        await AssertLogLoadPageFitsAsync(page, width);
        await CaptureAsync("loaded-after-poll");

        await search.PressAsync("Enter");
        await Expect(entries).ToHaveCountAsync(0);
        await Expect(detail).Not.ToContainTextAsync("LOAD-DETAIL-500");
        await Expect(copy).ToHaveCountAsync(0);

        var from = page.GetByLabel(english ? "Start time" : "開始時間", new() { Exact = true });
        var to = page.GetByLabel(english ? "End time" : "結束時間", new() { Exact = true });
        await keyword.FillAsync("");
        await from.FillAsync($"{expectedDay}T05:40");
        await to.FillAsync($"{expectedDay}T05:40");
        await to.PressAsync("Tab");
        await search.PressAsync("Enter");
        await Expect(entries).ToHaveCountAsync(1);
        await Expect(entries.First).ToContainTextAsync("LOAD-LOG-500");
        await entries.First.PressAsync("Enter");
        await Expect(detail.Locator("time")).ToHaveTextAsync($"{expectedDay.Replace('-', '/')} 05:40:00");
        await CaptureAsync("browser-time-filter");
        await to.FillAsync($"{expectedDay}T05:39");
        await to.PressAsync("Tab");
        await search.PressAsync("Enter");
        await Expect(page.Locator(".logs-load-error")).ToContainTextAsync(english ? "end time at or after" : "結束時間不得早於");
        await Expect(entries.First).ToContainTextAsync("LOAD-LOG-500");

        Task CaptureAsync(string scene) => SaveLogLoadScreenshotAsync(page, $"log-readback-{width}-{(english ? "en" : "zh-Hant")}-{scene}");
    }
}
