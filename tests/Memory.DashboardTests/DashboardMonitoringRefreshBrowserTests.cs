using System.Globalization;
using FluentAssertions;
using Memory.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed class DashboardMonitoringRefreshBrowserTests
{
    public static IEnumerable<object[]> SnapshotRecoveryViewports =>
        from viewport in DashboardBrowserUiTests.DomainLoadViewports
        from resourcesOnly in new[] { false, true }
        from language in resourcesOnly ? new object[] { false, true } : new[] { viewport[2] }
        select new[] { viewport[0], viewport[1], language, resourcesOnly };

    [Theory]
    [MemberData(nameof(SnapshotRecoveryViewports))]
    [InlineData(375, 800, false, true)]
    [InlineData(375, 800, true, true)]
    public async Task Monitoring_routes_clear_a_denied_snapshot_and_allow_keyboard_recovery(int width, int height, bool english, bool resourcesOnly)
    {
        var route = resourcesOnly ? "/service-resources" : "/monitoring";
        var captured = new DateTimeOffset(2026, 12, 4, 1, 0, 0, TimeSpan.Zero);
        var recoveryStates = new (string State, string Health, string StateZh, string StateEn, string HealthZh, string HealthEn)[]
        {
            ("restarting", "starting", "重新啟動中", "Restarting", "啟動中", "Starting"),
            ("paused", "n/a", "已暫停", "Paused", "未提供", "Unavailable"),
            ("dead", "unhealthy", "已失效", "Dead", "異常", "Unhealthy"),
            ("created", "unknown", "已建立", "Created", "未知", "Unknown"),
            ("removing", "none", "移除中", "Removing", "未設定健康檢查", "No health check"),
            ("runtime/state-id", "pending", "runtime/state-id", "runtime/state-id", "pending", "pending")
        };
        var snapshot = Snapshot(captured, 100, 20, 7) with
        {
            Namespace = "SYNTHETIC-MONITORING-INITIAL",
            DependencyResources = new("Healthy", "", Enumerable.Range(1, 500).Select(index =>
                new DockerContainerMetricResult($"LOAD-COMPOSE-{index:000}-跨部門-{new string('W', 85)}", $"service-{index:000}",
                    "image:v1", index <= recoveryStates.Length ? recoveryStates[index - 1].State : "running",
                    index <= recoveryStates.Length ? recoveryStates[index - 1].Health : "healthy",
                    index, 25.3, 4_194_304, 524_288_000, 20_480, 30_720, 40_960, 51_200)).ToArray(), []),
            ResourceSamples = Enumerable.Range(1, 500).Select(index =>
                new DashboardResourceSampleResult(captured.AddSeconds(index - 500), 31, 25, 4_194_304, 20_480,
                    30_720, 40_960, 51_200, index, index * 2)).ToArray()
        };
        var status = StatusCodes.Status200OK;
        var recovered = false;
        var denyCache = false;
        var graphStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGraph = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();
        api.MapGet("/api/dashboard/monitoring", () =>
        {
            var current = Volatile.Read(ref status);
            return current == StatusCodes.Status200OK
                ? Results.Json(Volatile.Read(ref recovered)
                    ? snapshot with { Namespace = "SYNTHETIC-MONITORING-RECOVERED", ContextSavings = Snapshot(captured.AddMinutes(1), 120, 40, 29).ContextSavings }
                    : snapshot)
                : Results.Problem(detail: "PRIVATE-MONITORING-DIAGNOSTIC", statusCode: current);
        });
        api.MapGet("/api/dashboard/cache-metrics", async (string period, CancellationToken token) =>
        {
            if (Volatile.Read(ref denyCache) && period == "3D")
            {
                await graphStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                return Results.Problem(detail: "PRIVATE-CACHE-DIAGNOSTIC", statusCode: StatusCodes.Status403Forbidden);
            }
            return Results.Json(new CacheMetricsWindowResult(true, period, captured.AddDays(-1), captured, captured, "Observed", 0,
                [new("final-result", "interactive", 5, 1, 0, 0, 0, 0, 0),
                    new("query-compute", "interactive", 0, 0, 0, 0, 0, 0, DurationMs: 300, Observations: 2)], []));
        });
        api.MapGet("/api/dashboard/graph-refresh", async (CancellationToken token) =>
        {
            if (Volatile.Read(ref denyCache))
            {
                graphStarted.TrySetResult();
                await releaseGraph.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            }
            return Results.Json(new DashboardGraphRefreshStatus("global", 42, "incremental", captured, captured, captured,
                2, 8, true, false, 3, 39, 120, 20, 0, string.Empty));
        });
        await api.StartAsync();
        var fixture = new DashboardBrowserFixture(new Uri(api.Urls.Single()));
        try
        {
            await fixture.InitializeAsync();
            await using var context = await fixture.CreateContextAsync(new("monitoring-snapshot-recovery", width, height));
            var page = await context.NewPageAsync();
            await page.GotoAsync(new Uri(fixture.BaseUri, route).ToString());
            await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/login");
            await page.Locator("input[name='Username']").FillAsync("admin");
            await page.Locator("input[name='Password']").FillAsync("ContextHub!123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == route);
            if (english)
            {
                await page.GotoAsync(new Uri(fixture.BaseUri, "/preferences").ToString());
                await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
                await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
                await page.GotoAsync(new Uri(fixture.BaseUri, route).ToString());
            }
            await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
            var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "刷新", Exact = true });
            var view = page.Locator(".monitoring-page-stack");
            var error = page.Locator(".monitoring-page-body > .inline-error");
            await Expect(view).ToBeVisibleAsync();
            if (resourcesOnly)
            {
                var region = page.Locator(".service-resources-table");
                var rows = region.Locator("tbody tr");
                await Expect(rows).ToHaveCountAsync(500);
                await CaptureAsync("compose-status-first-page");
                await CheckComposeStatesAsync(region, rows);
                await Expect(rows.Last).ToContainTextAsync("LOAD-COMPOSE-500");
                await region.FocusAsync();
                await region.PressAsync("Control+End");
                await Expect(region).ToBeFocusedAsync();
                await Expect(rows.Last).ToBeInViewportAsync();
            }
            else
            {
                await Expect(view).ToContainTextAsync("SYNTHETIC-MONITORING-INITIAL");
                await Expect(view.Locator(".monitoring-context-savings-panel time").First).ToContainTextAsync("2026/12/");
                await Expect(view.Locator(".resource-chart-panel-meta")).ToContainTextAsync(english ? "500 recent samples" : "500 筆樣本");
                await Expect(view.Locator(".cache-telemetry-panel")).ToContainTextAsync(english ? "Weighted average duration" : "累計耗時加權平均");
            }

            Volatile.Write(ref status, StatusCodes.Status503ServiceUnavailable);
            await refresh.PressAsync("Enter");
            await Expect(error).ToContainTextAsync(english ? "Showing the last available data" : "保留最後一份可用資料");
            await Expect(error).ToContainTextAsync("503");
            await Expect(view).ToBeVisibleAsync();
            await CaptureAsync("transient");
            Volatile.Write(ref status, StatusCodes.Status403Forbidden);
            await refresh.PressAsync("Enter");
            await Expect(error).ToContainTextAsync("403");
            await CaptureAsync("denied");
            await Expect(view).ToHaveCountAsync(0, new() { Timeout = 2_000 });
            await Expect(error).Not.ToContainTextAsync("PRIVATE-MONITORING-DIAGNOSTIC");
            Volatile.Write(ref recovered, true);
            Volatile.Write(ref status, StatusCodes.Status200OK);
            await refresh.PressAsync("Enter");
            await Expect(view).ToBeVisibleAsync();
            await Expect(error).ToHaveCountAsync(0);
            await Expect(view).ToContainTextAsync(resourcesOnly ? "LOAD-COMPOSE-500" : "SYNTHETIC-MONITORING-RECOVERED");
            if (resourcesOnly)
            {
                await page.ReloadAsync();
                await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
                var region = page.Locator(".service-resources-table");
                await CheckComposeStatesAsync(region, region.Locator("tbody tr"));
                await CaptureAsync("compose-status-after-reload");
            }
            var pageOverflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
            pageOverflow.Should().BeInRange(0, 1);
            await CaptureAsync("recovered");

            if (!resourcesOnly && width == 390)
            {
                var cache = page.Locator(".cache-telemetry-panel");
                await Expect(cache.GetByTestId("interactive-cache-rate")).ToBeVisibleAsync();
                Volatile.Write(ref denyCache, true);
                try
                {
                    await cache.GetByRole(AriaRole.Button, new() { Name = "3D", Exact = true }).PressAsync("Enter");
                    await graphStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Expect(error).ToContainTextAsync("403");
                    await Expect(cache).ToHaveCountAsync(0);
                    await Expect(view).ToHaveCountAsync(0);
                    await Expect(error).Not.ToContainTextAsync("PRIVATE-CACHE-DIAGNOSTIC");
                    await CaptureAsync("cache-denied");
                }
                finally
                {
                    Volatile.Write(ref denyCache, false);
                    releaseGraph.TrySetResult();
                }
                await refresh.PressAsync("Enter");
                await Expect(cache.GetByTestId("interactive-cache-rate")).ToBeVisibleAsync();
                await Expect(error).ToHaveCountAsync(0);
            }

            async Task CaptureAsync(string scene)
            {
                Directory.CreateDirectory(fixture.ArtifactDirectory);
                var name = $"snapshot-{route[1..]}-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
                await page.ScreenshotAsync(new() { Path = Path.Combine(fixture.ArtifactDirectory, name) });
            }

            async Task CheckComposeStatesAsync(ILocator region, ILocator rows)
            {
                var headers = region.GetByRole(AriaRole.Columnheader);
                string[] expectedHeaders = english
                    ? ["Service", "Container", "Container state", "Health", "CPU", "Memory", "Network", "Disk I/O", "Restarts"]
                    : ["服務", "容器", "容器狀態", "健康狀態", "CPU", "記憶體", "網路", "磁碟 I/O", "重啟次數"];
                await Expect(headers).ToHaveTextAsync(expectedHeaders);
                await Expect(rows).ToHaveCountAsync(500);
                for (var index = 0; index < recoveryStates.Length; index++)
                {
                    var states = recoveryStates[index];
                    var cells = rows.Nth(index).GetByRole(AriaRole.Cell);
                    await Expect(cells.Nth(2)).ToHaveTextAsync(english ? states.StateEn : states.StateZh);
                    await Expect(cells.Nth(3)).ToHaveTextAsync(english ? states.HealthEn : states.HealthZh);
                    await Expect(cells.Nth(2).Locator("data")).ToHaveAttributeAsync("value", states.State);
                    await Expect(cells.Nth(3).Locator("data")).ToHaveAttributeAsync("value", states.Health);
                }
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Monitoring_polls_new_snapshots_and_serializes_manual_refresh_with_the_timer()
    {
        var initial = new DateTimeOffset(2026, 12, 4, 1, 0, 0, TimeSpan.Zero);
        var polled = initial.AddMinutes(1);
        var refreshed = initial.AddMinutes(2);
        var recovered = initial.AddMinutes(3);
        DashboardContextSavingsTrendPointResult[] trend =
        [
            new(initial.AddMinutes(-3), 100, 75, 25, 25),
            new(initial.AddMinutes(-2), 100, 25, 75, 75),
            new(initial.AddMinutes(-1), 0, 10, -10, 0),
            new(initial, 100, 125, -25, -25)
        ];
        Func<CancellationToken, Task<IResult>> respond = _ => Task.FromResult(Results.Json(Snapshot(initial, 100, 20, 7, trend)));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();
        api.MapGet("/api/dashboard/monitoring", (CancellationToken ct) => Volatile.Read(ref respond)(ct));
        await api.StartAsync();

        var fixture = new DashboardBrowserFixture(new Uri(api.Urls.Single()));
        try
        {
            await fixture.InitializeAsync();
            await using var context = await fixture.CreateContextAsync(new("monitoring-refresh", 1366, 768));
            var page = await context.NewPageAsync();
            await page.GotoAsync(new Uri(fixture.BaseUri, "/monitoring").ToString());
            await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/login");
            await page.Locator("input[name='Username']").FillAsync("admin");
            await page.Locator("input[name='Password']").FillAsync("ContextHub!123");
            await Task.WhenAll(
                page.WaitForURLAsync("**/monitoring"),
                page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync());
            await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();

            var panel = page.Locator(".monitoring-context-savings-panel");
            var window = panel.Locator(".monitoring-context-savings-window")
                .Filter(new() { HasText = "24H 節省量 / 快取命中率" });
            var calls = window.Locator(".context-savings-call-count").Filter(new() { HasText = "實際呼叫次數" });
            var time = panel.Locator(".monitoring-context-savings-grid article")
                .Filter(new() { Has = page.GetByText("Context 節省快照", new() { Exact = true }) }).Locator("time");
            var refreshButton = page.Locator(".page-actions-primary").GetByRole(AriaRole.Button, new() { Name = "刷新", Exact = true });
            var error = page.Locator(".monitoring-page-body > .inline-error");

            await ExpectSnapshotAsync("淨節省 80 個 token", "實際呼叫次數：7 次", initial);
            var chart = panel.GetByRole(AriaRole.Img, new() { Name = "Context 淨節省比例趨勢" });
            var segments = chart.Locator("polyline.savings");
            await Expect(segments).ToHaveCountAsync(2);
            await Expect(segments.Nth(0)).ToHaveAttributeAsync("points", "6,48 82,8");
            await Expect(segments.Nth(1)).ToHaveAttributeAsync("points", "234,88");
            await Expect(chart.Locator("circle.context-savings-point")).ToHaveCountAsync(3);
            await Expect(chart.Locator("circle.context-savings-point[cx='234'][cy='88']")).ToBeVisibleAsync();

            Volatile.Write(ref respond, SnapshotResponse(polled, 100, 130, 11));
            await ExpectSnapshotAsync("淨增加 30 個 token", "實際呼叫次數：11 次", polled);

            var firstRefreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var overlappingRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayedRequests = 0;
            Volatile.Write(ref respond, async ct =>
            {
                if (Interlocked.Increment(ref delayedRequests) == 1)
                    firstRefreshEntered.TrySetResult();
                else if (!releaseRefresh.Task.IsCompleted)
                    overlappingRefresh.TrySetResult();
                await releaseRefresh.Task.WaitAsync(ct);
                return Results.Json(Snapshot(refreshed, 150, 35, 18));
            });
            try
            {
                await refreshButton.ClickAsync();
                await firstRefreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Expect(refreshButton).ToBeDisabledAsync();
                await ExpectSnapshotAsync("淨增加 30 個 token", "實際呼叫次數：11 次", polled);

                var timerTick = Task.Delay(TimeSpan.FromSeconds(DashboardSnapshotPollingDefaults.Create().DependencyResourcesSeconds + 1));
                (await Task.WhenAny(overlappingRefresh.Task, timerTick)).Should().BeSameAs(timerTick);
            }
            finally
            {
                releaseRefresh.TrySetResult();
            }
            await ExpectSnapshotAsync("淨節省 115 個 token", "實際呼叫次數：18 次", refreshed);

            Volatile.Write(ref respond, _ => Task.FromResult(Results.StatusCode(StatusCodes.Status503ServiceUnavailable)));
            await Expect(error).ToContainTextAsync("刷新失敗，保留最後一份可用資料", new() { Timeout = 15000 });
            await ExpectSnapshotAsync("淨節省 115 個 token", "實際呼叫次數：18 次", refreshed);

            Volatile.Write(ref respond, SnapshotResponse(recovered, 150, 45, 22));
            await ExpectSnapshotAsync("淨節省 105 個 token", "實際呼叫次數：22 次", recovered);
            await Expect(error).ToHaveCountAsync(0);

            async Task ExpectSnapshotAsync(string net, string callCount, DateTimeOffset captured)
            {
                await Expect(window.Locator("strong")).ToHaveTextAsync(net, new() { Timeout = 15000 });
                await Expect(calls).ToHaveTextAsync(callCount);
                await Expect(time).ToHaveAttributeAsync("datetime", captured.ToString("O", CultureInfo.InvariantCulture));
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static Func<CancellationToken, Task<IResult>> SnapshotResponse(DateTimeOffset captured, int baseline, int returned, int calls)
        => _ => Task.FromResult(Results.Json(Snapshot(captured, baseline, returned, calls)));

    private static DashboardMonitoringResult Snapshot(
        DateTimeOffset captured, int baseline, int returned, int calls,
        IReadOnlyList<DashboardContextSavingsTrendPointResult>? trend = null)
    {
        var start = captured.AddHours(-24);
        var net = baseline - returned;
        var percent = net * 100d / baseline;
        var window = new DashboardContextSavingsWindowResult("24h", "24H", true, 1, baseline, returned, net, percent, "High",
            100, 0, start, captured, captured, ActualToolCallCount: calls, PositiveSavedTokens: Math.Max(net, 0),
            IncreasedTokens: Math.Max(-net, 0), UnusableSampleCount: 0, SavingsCalculationVersion: "net-br-v1");
        var savings = new DashboardContextSavingsResult(true, 1, baseline, returned, net, percent, "High", 100, 0,
            start, captured, trend ?? [], HasRecentData: true, LastSampleAtUtc: captured, Windows: [window], ActualToolCallCount: calls);
        var status = new DashboardPageSnapshotStatusResult(captured, false, string.Empty,
            [new(DashboardSnapshotKeys.ContextSavings, "Context 節省快照", captured, 60, false, string.Empty, string.Empty)]);
        return new DashboardMonitoringResult("browser-test", "test", captured, [], captured,
            new("Healthy", string.Empty, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, string.Empty),
            new("Healthy", string.Empty, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, string.Empty, 0),
            status, ContextSavings: savings);
    }
}
