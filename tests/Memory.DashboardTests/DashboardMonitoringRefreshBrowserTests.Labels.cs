using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardMonitoringRefreshBrowserTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Monitoring_labels_stay_localized_during_snapshot_failure_and_recovery(int width, int height, bool english)
    {
        var captured = new DateTimeOffset(2026, 12, 4, 1, 0, 0, TimeSpan.Zero);
        var recoveredAt = captured.AddMinutes(1);
        var zone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var initial = Snapshot(captured, 100, 20, 7) with { Namespace = "SYNTHETIC-EMPTY-SAVINGS", ContextSavings = null };
        var recovery = Snapshot(recoveredAt, 100, 25, 9) with { Namespace = "SYNTHETIC-RECOVERED-SAVINGS" };
        var status = StatusCodes.Status200OK;
        var recovered = false;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();
        api.MapGet("/api/dashboard/monitoring", () => Volatile.Read(ref status) == StatusCodes.Status200OK
            ? Results.Json(Volatile.Read(ref recovered) ? recovery : initial)
            : Results.Problem(detail: "SYNTHETIC-PRIVATE-MONITORING-DETAIL", statusCode: StatusCodes.Status503ServiceUnavailable));
        await api.StartAsync();

        var fixture = new DashboardBrowserFixture(new Uri(api.Urls.Single()));
        try
        {
            await fixture.InitializeAsync();
            await using var context = await fixture.CreateContextAsync(new("monitoring-label-recovery", width, height), zone);
            var page = await context.NewPageAsync();
            var route = new Uri(fixture.BaseUri, "/monitoring").ToString();
            await page.GotoAsync(route);
            await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/login");
            await page.Locator("input[name='Username']").FillAsync("admin");
            await page.Locator("input[name='Password']").FillAsync("ContextHub!123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.WaitForURLAsync(route);
            if (english)
            {
                await page.GotoAsync(new Uri(fixture.BaseUri, "/preferences").ToString());
                await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
                await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
                await page.GotoAsync(route);
            }

            await page.ReloadAsync();
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
            await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
            var stack = page.Locator(".monitoring-page-stack");
            var panel = page.Locator(".monitoring-context-savings-panel");
            var chart = panel.GetByRole(AriaRole.Img, new()
            {
                Name = Text("上下文淨節省比例趨勢", "Monitoring net context saving percent trend"),
                Exact = true
            });
            var alert = page.GetByRole(AriaRole.Alert).And(page.Locator(".monitoring-load-error"));
            var refresh = page.GetByRole(AriaRole.Button, new() { Name = Text("刷新", "Refresh"), Exact = true });
            await Expect(stack).ToContainTextAsync("SYNTHETIC-EMPTY-SAVINGS");
            await Expect(chart).ToBeVisibleAsync();
            await Expect(chart.Locator("polyline.savings")).ToHaveCountAsync(0);
            await Expect(panel).ToContainTextAsync(Text(
                "未知（等待可核對的工作上下文遙測樣本）", "Unknown. Waiting for verifiable working-context telemetry."));
            await Expect(panel).ToContainTextAsync(Text("上下文節省量快照", "Context savings snapshot"));
            var postgres = stack.Locator(".monitoring-telemetry-panel").Filter(new()
            {
                Has = page.GetByText("PostgreSQL", new() { Exact = true })
            });
            var storageHelp = postgres.GetByRole(AriaRole.Button, new()
            {
                Name = Text("顯示儲存量說明", "About storage usage"),
                Exact = true
            });
            await storageHelp.FocusAsync();
            var storageTip = storageHelp.Locator("..").GetByRole(AriaRole.Tooltip);
            await Expect(storageTip).ToContainTextAsync(Text(
                "Docker 未回報儲存卷用量時", "with current database size as a fallback"));
            await page.Keyboard.PressAsync("Escape");
            await Expect(storageTip).ToBeHiddenAsync();
            await Expect(storageHelp).ToBeFocusedAsync();
            await Expect(stack).ToContainTextAsync(Text("未偵測到 Compose 容器", "Compose container unavailable"));

            Volatile.Write(ref status, StatusCodes.Status503ServiceUnavailable);
            await Expect(refresh).ToBeEnabledAsync();
            await refresh.PressAsync("Enter");
            await Expect(alert).ToContainTextAsync("503");
            await Expect(alert).ToContainTextAsync(Text("保留最後一份可用資料", "Showing the last available data"));
            await Expect(alert).Not.ToContainTextAsync("SYNTHETIC-PRIVATE-MONITORING-DETAIL");
            await Expect(stack).ToContainTextAsync("SYNTHETIC-EMPTY-SAVINGS");
            await Expect(chart.Locator("polyline.savings")).ToHaveCountAsync(0);

            Volatile.Write(ref recovered, true);
            Volatile.Write(ref status, StatusCodes.Status200OK);
            await Expect(refresh).ToBeEnabledAsync();
            await refresh.PressAsync("Enter");
            await Expect(stack).ToContainTextAsync("SYNTHETIC-RECOVERED-SAVINGS");
            await Expect(alert).ToHaveCountAsync(0);
            await Expect(panel).ToContainTextAsync(Text("成功取得工作上下文的遙測樣本", "Successful working-context telemetry"));
            await Expect(panel).ToContainTextAsync(Text("淨節省 75 個 token", "Net savings 75 tokens"));
            var snapshotTime = panel.Locator("article").Filter(new()
            {
                Has = page.GetByText(Text("上下文節省量快照", "Context savings snapshot"), new() { Exact = true })
            }).Locator("time");
            await Expect(snapshotTime).ToHaveAttributeAsync("datetime", recoveredAt.ToString("O", CultureInfo.InvariantCulture));
            var localized = TimeZoneInfo.ConvertTime(recoveredAt, TimeZoneInfo.FindSystemTimeZoneById(zone));
            await Expect(snapshotTime).ToHaveTextAsync(localized.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture));
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
            await panel.ScrollIntoViewIfNeededAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(fixture.ArtifactDirectory, $"monitoring-label-recovery-{width}.png") });
        }
        finally
        {
            await fixture.DisposeAsync();
        }

        string Text(string zh, string en) => english ? en : zh;
    }
}
