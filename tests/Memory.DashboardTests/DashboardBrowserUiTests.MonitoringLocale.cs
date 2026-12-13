using System.Globalization;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> HelpLocaleViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Monitoring_redis_reports_an_unset_memory_limit_as_unconfigured(bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("monitoring-redis-no-memory-limit", 390, 844));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/monitoring?monitoringLocale=true&redisNoMemoryLimit=true", english);
        var limit = page.GetByRole(AriaRole.Button, new() { Name = english ? "About memory limit" : "顯示記憶體上限說明", Exact = true });
        await Expect(limit.Locator("../../..").Locator("dd")).ToHaveTextAsync(english ? "No limit configured" : "未設定上限");
    }

    [Theory]
    [MemberData(nameof(HelpLocaleViewports))]
    public async Task Monitoring_500_samples_keeps_units_tooltip_and_local_dates_in_the_selected_language(int width, int height, bool english)
    {
        var language = english ? "en" : "zh-Hant";
        var zone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        await using var context = await _fixture.CreateContextAsync(new("monitoring-locale", width, height), zone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/monitoring?monitoringLocale=true", english);

        try
        {
            await VerifyLocaleAsync();
        }
        catch
        {
            await page.Locator(".monitoring-context-savings-panel").ScrollIntoViewIfNeededAsync();
            await CaptureAsync("baseline-labels");
            throw;
        }
        await page.ReloadAsync();
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        await VerifyLocaleAsync();
        var overflow = await page.Locator("html, main").EvaluateAllAsync<int[]>("elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
        await page.Locator(".monitoring-context-savings-window").First.ScrollIntoViewIfNeededAsync();
        await CaptureAsync("localized-window-after-reload");

        async Task VerifyLocaleAsync()
        {
            await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", language);
            await Expect(page.Locator(".resource-chart-panel-meta")).ToContainTextAsync(english ? "500 recent samples" : "500 筆樣本");
            var savings = page.Locator(".monitoring-context-savings-panel");
            var first = savings.Locator(".monitoring-context-savings-window").First;
            await Expect(first).ToContainTextAsync(english ? "Same-sample baseline 48,250 / returned 9,640" : "同批基準 48,250 / 回傳 9,640", new() { Timeout = 3_000 });
            await Expect(first).ToContainTextAsync(english ? "Net savings 38,610 tokens" : "淨節省 38,610 個 token");
            await Expect(savings).ToContainTextAsync(english ? "9,640 returned tokens" : "回傳 9,640 個 token");
            var tokenHelp = first.GetByRole(AriaRole.Button, new() { Name = english ? "About 24H token counting" : "顯示 24H token 計數說明" });
            await tokenHelp.FocusAsync();
            var tokenTip = first.GetByRole(AriaRole.Tooltip);
            await Expect(tokenTip).ToContainTextAsync(english ? "exact tokenizer counts" : "精準計數涵蓋率");
            await VerifyTooltipAsync(tokenHelp, tokenTip);
            await DismissTooltipAsync(tokenHelp, tokenTip);
            var end = first.Locator("time").Nth(1);
            var expected = new DateTimeOffset(2026, 12, 4, 0, 15, 0, TimeSpan.Zero);
            var parsed = DateTimeOffset.Parse(await end.GetAttributeAsync("datetime") ?? "", CultureInfo.InvariantCulture);
            parsed.Should().Be(expected);
            var local = TimeZoneInfo.ConvertTime(expected, TimeZoneInfo.FindSystemTimeZoneById(zone));
            await Expect(end).ToHaveTextAsync(local.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture));
            var redis = page.Locator(".monitoring-telemetry-panel").Filter(new() { Has = page.GetByText("Redis", new() { Exact = true }) });
            var status = redis.Locator(".monitoring-telemetry-header .status-badge");
            var statusLines = await status.EvaluateAsync<int>("element => { const range = new Range(); range.selectNodeContents(element); return range.getClientRects().length; }");
            statusLines.Should().Be(1, "the Redis status should stay on one line");
            await Expect(redis).ToContainTextAsync(english ? "100,000 lookups" : "100,000 次查詢");
            await Expect(redis).ToContainTextAsync(english ? "8,000 lookups" : "8,000 次查詢");
            var help = redis.GetByRole(AriaRole.Button, new() { Name = english ? "About Redis hit rate" : "顯示 Redis 命中率說明", Exact = true });
            await redis.GetByRole(AriaRole.Button, new() { Name = english ? "About memory used" : "顯示已用記憶體說明", Exact = true }).FocusAsync();
            await page.Keyboard.PressAsync("Tab");
            await Expect(help).ToBeFocusedAsync();
            var tip = redis.GetByRole(AriaRole.Tooltip);
            await Expect(tip).ToContainTextAsync(english ? "Redis keyspace hits divided by hits plus misses." : "命中次數除以查詢總次數");
            await VerifyTooltipAsync(help, tip);
            await CaptureAsync("redis-keyboard-tooltip");
            await DismissTooltipAsync(help, tip);
            var cacheHelp = redis.GetByRole(AriaRole.Button, new() { Name = english ? "About cache bypasses / errors" : "顯示快取略過錯誤說明", Exact = true });
            var writesHelp = redis.GetByRole(AriaRole.Button, new() { Name = english ? "About application cache writes" : "顯示應用快取寫入說明", Exact = true });
            await writesHelp.FocusAsync();
            await page.Keyboard.PressAsync("Tab");
            await Expect(cacheHelp).ToBeFocusedAsync();
            var cacheTip = cacheHelp.Locator("..").GetByRole(AriaRole.Tooltip);
            await Expect(cacheTip).ToContainTextAsync(english ? "serialization, and timeouts" : "序列化與逾時");
            await Expect(cacheHelp.Locator("../../..").Locator("dd")).ToHaveTextAsync("42 / 3");
            await VerifyTooltipAsync(cacheHelp, cacheTip);
            await CaptureAsync("redis-cache-errors");
            await DismissTooltipAsync(cacheHelp, cacheTip);
            var networkHelp = redis.GetByRole(AriaRole.Button, new() { Name = english ? "About total inbound traffic" : "顯示累積進站流量說明", Exact = true });
            await networkHelp.FocusAsync();
            var networkTip = networkHelp.Locator("..").GetByRole(AriaRole.Tooltip);
            await Expect(networkTip).ToContainTextAsync(english ? "Cumulative bytes received by the Redis server" : "Redis 伺服器累計收到的流量");
            await Expect(networkHelp.Locator("../../..").Locator("dd")).ToHaveTextAsync("16 MiB");
            await VerifyTooltipAsync(networkHelp, networkTip);
            await DismissTooltipAsync(networkHelp, networkTip);
            var postgres = page.Locator(".monitoring-telemetry-panel").Filter(new() { Has = page.GetByText("PostgreSQL", new() { Exact = true }) });
            var committedHelp = postgres.GetByRole(AriaRole.Button, new() { Name = english ? "About committed transactions" : "顯示交易已提交說明", Exact = true });
            var rollbackHelp = postgres.GetByRole(AriaRole.Button, new() { Name = english ? "About rolled-back transactions" : "顯示交易已回滾說明", Exact = true });
            await committedHelp.FocusAsync();
            await Expect(committedHelp.Locator("..").GetByRole(AriaRole.Tooltip))
                .ToContainTextAsync(english ? "Cumulative committed transactions." : "成功提交的交易累計次數");
            await page.Keyboard.PressAsync("Tab");
            await Expect(rollbackHelp).ToBeFocusedAsync();
            var rollbackTip = rollbackHelp.Locator("..").GetByRole(AriaRole.Tooltip);
            await Expect(rollbackTip).ToContainTextAsync(english ? "transaction timeouts, constraint violations, and retries" : "交易逾時、違反資料庫約束或應用程式重試");
            await VerifyTooltipAsync(rollbackHelp, rollbackTip);
            await CaptureAsync("postgres-keyboard-tooltip");
            await DismissTooltipAsync(rollbackHelp, rollbackTip);
            if (width == 768)
            {
                await committedHelp.FocusAsync();
                await rollbackHelp.HoverAsync();
                await VerifyTooltipAsync(rollbackHelp, rollbackTip);
                await page.Mouse.MoveAsync(0, 0);
                await Expect(rollbackTip).ToBeHiddenAsync();
                var adjacentHelp = redis.GetByRole(AriaRole.Button, new() { Name = english ? "About memory used" : "顯示已用記憶體說明", Exact = true });
                await adjacentHelp.FocusAsync();
                await help.HoverAsync();
                var hoveredTip = help.Locator("..").GetByRole(AriaRole.Tooltip);
                await Expect(hoveredTip).ToBeVisibleAsync();
                await DismissTooltipAsync(adjacentHelp, hoveredTip);
                await page.Mouse.MoveAsync(0, 0);
            }
        }

        async Task VerifyTooltipAsync(ILocator help, ILocator tip)
        {
            await Expect(help).ToHaveAttributeAsync("aria-describedby", await tip.GetAttributeAsync("id") ?? "missing-description");
            await Expect(tip).ToBeVisibleAsync();
            var insideViewport = await tip.EvaluateAsync<bool>("element => { const rect = element.getBoundingClientRect(); return rect.left >= 0 && rect.right <= document.documentElement.clientWidth; }");
            insideViewport.Should().BeTrue();
        }

        async Task DismissTooltipAsync(ILocator help, ILocator tip)
        {
            await page.Keyboard.PressAsync("Escape");
            await Expect(tip).ToBeHiddenAsync();
            await Expect(help).ToBeFocusedAsync();
        }

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"monitoring-locale-{width}-{language}-{scene}.png") });
        }
    }
}
