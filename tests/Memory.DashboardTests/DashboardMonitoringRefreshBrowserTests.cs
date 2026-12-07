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

            await ExpectSnapshotAsync("淨節省 80 tokens", "實際呼叫次數：7 次", initial);
            var chart = panel.GetByRole(AriaRole.Img, new() { Name = "Monitoring net context saving percent trend" });
            var segments = chart.Locator("polyline.savings");
            await Expect(segments).ToHaveCountAsync(2);
            await Expect(segments.Nth(0)).ToHaveAttributeAsync("points", "6,48 82,8");
            await Expect(segments.Nth(1)).ToHaveAttributeAsync("points", "234,88");
            await Expect(chart.Locator("circle.context-savings-point")).ToHaveCountAsync(3);
            await Expect(chart.Locator("circle.context-savings-point[cx='234'][cy='88']")).ToBeVisibleAsync();

            Volatile.Write(ref respond, SnapshotResponse(polled, 100, 130, 11));
            await ExpectSnapshotAsync("淨增加 30 tokens", "實際呼叫次數：11 次", polled);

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
                await ExpectSnapshotAsync("淨增加 30 tokens", "實際呼叫次數：11 次", polled);

                var timerTick = Task.Delay(TimeSpan.FromSeconds(DashboardSnapshotPollingDefaults.Create().DependencyResourcesSeconds + 1));
                (await Task.WhenAny(overlappingRefresh.Task, timerTick)).Should().BeSameAs(timerTick);
            }
            finally
            {
                releaseRefresh.TrySetResult();
            }
            await ExpectSnapshotAsync("淨節省 115 tokens", "實際呼叫次數：18 次", refreshed);

            Volatile.Write(ref respond, _ => Task.FromResult(Results.StatusCode(StatusCodes.Status503ServiceUnavailable)));
            await Expect(error).ToContainTextAsync("刷新失敗，保留最後一份可用資料", new() { Timeout = 15000 });
            await ExpectSnapshotAsync("淨節省 115 tokens", "實際呼叫次數：18 次", refreshed);

            Volatile.Write(ref respond, SnapshotResponse(recovered, 150, 45, 22));
            await ExpectSnapshotAsync("淨節省 105 tokens", "實際呼叫次數：22 次", recovered);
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
