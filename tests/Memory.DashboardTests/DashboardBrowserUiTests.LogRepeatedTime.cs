using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> LogRepeatedTimeViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(LogRepeatedTimeViewports))]
    public async Task Logs_time_filter_can_search_either_occurrence_and_reject_a_nonexistent_time(int width, int height, bool english)
    {
        var lordHowe = width is 390 or 1024;
        var timeZone = lordHowe ? "Australia/Lord_Howe" : "America/New_York";
        var date = lordHowe ? "2026-04-05" : "2026-11-01";
        var gap = lordHowe ? "2026-10-04T02:15" : "2026-03-08T02:15";
        var prefix = lordHowe ? "DST-LH-" : "DST-NY-";
        var firstUtc = lordHowe ? "2026-04-04T14:40:00" : "2026-11-01T05:40:00";
        var secondUtc = lordHowe ? "2026-04-04T15:10:00" : "2026-11-01T06:40:00";
        await using var context = await _fixture.CreateContextAsync(new("logs-repeated-clock", width, height), timeZone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/logs?logLoad=500&logRepeatedTime=true", english);
        var keyword = page.GetByLabel(Text("關鍵字", "Keyword"), new() { Exact = true });
        var from = page.GetByLabel(Text("開始時間", "Start time"), new() { Exact = true });
        var to = page.GetByLabel(Text("結束時間", "End time"), new() { Exact = true });
        var firstChoice = page.GetByRole(AriaRole.Combobox, new() { Name = Text("開始時間出現次序", "Start time occurrence"), Exact = true });
        var lastChoice = page.GetByRole(AriaRole.Combobox, new() { Name = Text("結束時間出現次序", "End time occurrence"), Exact = true });
        var search = page.GetByRole(AriaRole.Button, new() { Name = Text("查詢", "Search"), Exact = true });
        var entries = page.Locator(".logs-select-button");
        var times = page.Locator(".logs-table tbody time");

        await Expect(entries).ToHaveCountAsync(50);
        await keyword.FillAsync(prefix);
        await from.FillAsync($"{date}T01:40");
        await to.FillAsync($"{date}T01:40");
        await to.PressAsync("Tab");
        await Expect(from).ToHaveValueAsync($"{date.Replace('-', '/')} 01:40:00");
        await Expect(to).ToHaveValueAsync($"{date.Replace('-', '/')} 01:40:00");
        await search.PressAsync("Enter");
        await Expect(entries).ToHaveCountAsync(1);
        await Expect(entries.First).ToContainTextAsync(prefix + "FIRST");
        await Expect(times).ToHaveTextAsync($"{date.Replace('-', '/')} 01:40:00");
        await Expect(times).ToHaveAttributeAsync("datetime", new System.Text.RegularExpressions.Regex($"^{firstUtc}"));
        await CaptureAsync("first-occurrence");

        var fractionalTime = $"{date.Replace('-', '/')} 01:40:00.1";
        await from.FillAsync(fractionalTime);
        await to.FillAsync(fractionalTime);
        await to.PressAsync("Tab");
        await search.PressAsync("Enter");
        await Expect(entries).ToHaveCountAsync(0);
        await from.FillAsync($"{date}T01:40");
        await to.FillAsync($"{date}T01:40");
        await to.PressAsync("Tab");

        await Expect(firstChoice).ToBeVisibleAsync(new() { Timeout = 2_000 });
        await Expect(lastChoice).ToBeVisibleAsync(new() { Timeout = 2_000 });
        await firstChoice.PressAsync("End");
        await lastChoice.PressAsync("End");
        await Expect(firstChoice).ToHaveValueAsync("later");
        await Expect(lastChoice).ToHaveValueAsync("later");
        await search.PressAsync("Enter");
        await Expect(entries).ToHaveCountAsync(1);
        await Expect(entries.First).ToContainTextAsync(prefix + "SECOND");
        await Expect(times).ToHaveTextAsync($"{date.Replace('-', '/')} 01:40:00");
        await Expect(times).ToHaveAttributeAsync("datetime", new System.Text.RegularExpressions.Regex($"^{secondUtc}"));
        await CaptureAsync("second-occurrence");

        await firstChoice.PressAsync("Home");
        await search.PressAsync("Enter");
        await Expect(entries).ToHaveCountAsync(2);
        await Expect(entries.First).ToContainTextAsync(prefix + "SECOND");
        await Expect(entries.Last).ToContainTextAsync(prefix + "FIRST");
        await CaptureAsync("both-occurrences");

        var typedGap = gap.Replace('-', '/').Replace('T', ' ');
        await from.FillAsync(typedGap);
        await to.FillAsync(typedGap);
        await to.PressAsync("Tab");
        await search.PressAsync("Enter");
        await Expect(page.GetByRole(AriaRole.Alert).Filter(new() { HasText = Text("請輸入有效的本地時間", "Enter valid local times") })).ToBeVisibleAsync();
        await Expect(firstChoice).ToHaveCountAsync(0);
        await Expect(lastChoice).ToHaveCountAsync(0);
        await Expect(entries).ToHaveCountAsync(2);
        await CaptureAsync("nonexistent-time");

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"log-clock-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
            (await page.Locator("main").EvaluateAsync<int>("main => main.scrollWidth - main.clientWidth")).Should().BeInRange(0, 1);
        }
    }
}
