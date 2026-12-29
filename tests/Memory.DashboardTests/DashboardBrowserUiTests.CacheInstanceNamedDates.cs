using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false, "Asia/Taipei", "2026/11/30 08:10:13", "2026/12/01 08:10:09")]
    [InlineData(1440, 900, true, "America/Los_Angeles", "2026/11/29 16:10:13", "2026/11/30 16:10:09")]
    public async Task Cache_instance_dates_preserve_machine_identifiers_and_localize_help_text(
        int width, int height, bool english, string zone, string localStarted, string localPersisted)
    {
        var started = new DateTimeOffset(2026, 11, 30, 0, 10, 13, TimeSpan.Zero);
        var latest = new DateTimeOffset(2026, 12, 1, 0, 10, 9, TimeSpan.Zero);
        const string instanceId = "mcp-a";
        const string bootId = "fe1124d0-c26b-49f0-a705-2e8611f751c7";
        await using var context = await _fixture.CreateContextAsync(new("cache-instance-named-dates", width, height), zone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/monitoring?uiProfile=normal&cacheInstanceNamedDates=true", english);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();

        var panel = page.Locator(".cache-telemetry-panel");
        var table = panel.Locator(".cache-instance-table");
        await Expect(table).ToBeHiddenAsync();
        await panel.Locator(".cache-instance-details summary").PressAsync("Enter");
        await Expect(table).ToBeVisibleAsync();
        await Expect(table.GetByRole(AriaRole.Columnheader, new() { Name = Text("啟動", "Started"), Exact = true })).ToBeVisibleAsync();
        await Expect(table.GetByRole(AriaRole.Columnheader, new() { Name = Text("最近落盤", "Last persisted"), Exact = true })).ToBeVisibleAsync();
        var row = table.GetByRole(AriaRole.Row).Filter(new()
        {
            Has = page.GetByRole(AriaRole.Rowheader, new() { Name = instanceId, Exact = true })
        });
        await Expect(row).ToHaveCountAsync(1);
        await Expect(row.GetByRole(AriaRole.Cell).First).ToHaveTextAsync(bootId);
        await CheckTimeAsync(row.GetByRole(AriaRole.Cell).Nth(1).Locator("time"), started, localStarted);
        await CheckTimeAsync(row.GetByRole(AriaRole.Cell).Nth(2).Locator("time"), latest, localPersisted);
        var instances = panel.Locator(".cache-summary-card").Filter(new() { HasText = Text("已觀測程序啟動批次", "Observed process starts") });
        await Expect(instances).ToContainTextAsync(Text("以實例與啟動批次分開累計；重啟不覆寫歷史",
            "Counts are tracked by instance and boot. Previous counts are retained across restarts."));
        await Expect(panel.Locator(".cache-telemetry-note").Filter(new()
        {
            HasText = Text(
            "透過 HTTP 傳輸的 MCP 呼叫可能不屬於檢索，因此不將各項平均值相加。",
            "MCP over HTTP can include calls unrelated to retrieval, so each average applies to its own sample set.")
        })).ToBeVisibleAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));

        string Text(string zh, string en) => english ? en : zh;

        static async Task CheckTimeAsync(ILocator time, DateTimeOffset utc, string local)
        {
            await Expect(time).ToHaveAttributeAsync("datetime", utc.ToString("O", CultureInfo.InvariantCulture));
            await Expect(time).ToHaveTextAsync(local);
        }
    }
}
