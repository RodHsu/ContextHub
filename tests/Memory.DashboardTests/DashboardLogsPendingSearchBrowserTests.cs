using System.Collections.Concurrent;
using System.Globalization;
using Memory.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed class DashboardLogsPendingSearchBrowserTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Logs_keep_the_confirmed_empty_search_until_readback_and_recover_in_the_selected_locale(
        int width, int height, bool english)
    {
        const string route = "/logs";
        const string emptyQuery = "SYNTHETIC-EMPTY";
        const string recoveryQuery = "SYNTHETIC-RECOVER";
        var timestamp = new DateTimeOffset(2026, 11, 30, 15, 40, 0, TimeSpan.Zero);
        var row = new LogEntryResult(54321, "test", "fixture", "Warning", "SYNTHETIC-LOG-READBACK", "",
            "synthetic-trace", "synthetic-request", "{}", timestamp);
        var recoveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchAttempts = 0;
        var detailIds = new ConcurrentQueue<long>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();

        api.MapGet("/api/logs/search", async (string? query, CancellationToken token) =>
        {
            if (query != recoveryQuery)
                return Results.Json(Array.Empty<LogEntryResult>());
            if (Interlocked.Increment(ref searchAttempts) == 1)
            {
                recoveryEntered.TrySetResult();
                await releaseRecovery.Task.WaitAsync(token);
            }

            // Exhaust the HTTP client's three attempts before exercising the user's explicit retry.
            if (Volatile.Read(ref searchAttempts) <= 3)
                return Results.Problem(detail: "PRIVATE-SYNTHETIC-SEARCH-DETAIL", statusCode: StatusCodes.Status409Conflict);

            return Results.Json(new[] { row });
        });
        api.MapGet("/api/logs/{id:long}", (long id) =>
        {
            detailIds.Enqueue(id);
            if (id != row.Id)
                return Results.NotFound();
            if (detailIds.Count == 1)
                return Results.Problem(detail: "PRIVATE-SYNTHETIC-LOG-DETAIL", statusCode: StatusCodes.Status503ServiceUnavailable);

            return Results.Json(row with { PayloadJson = """{"detail":"SYNTHETIC-EXACT-LOG-ID"}""" });
        });

        await api.StartAsync();
        var fixture = new DashboardBrowserFixture(new Uri(api.Urls.Single()));
        try
        {
            await fixture.InitializeAsync();
            var zone = Text("Pacific/Kiritimati", "Pacific/Honolulu");
            await using var context = await fixture.CreateContextAsync(new("logs-pending-search", width, height), zone);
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
                await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
                await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", "en");
                await page.GotoAsync(new Uri(fixture.BaseUri, route).ToString());
            }
            await page.ReloadAsync();
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
            await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();

            var search = page.GetByRole(AriaRole.Button, new() { Name = Text("查詢", "Search"), Exact = true });
            var keyword = page.GetByLabel(Text("關鍵字", "Keyword"), new() { Exact = true });
            var empty = page.Locator(".logs-search-status[role='status'] .logs-empty-result");
            var applied = page.Locator(".logs-applied-query");
            var table = page.Locator(".logs-table-shell");
            await keyword.FillAsync(emptyQuery);
            await search.PressAsync("Enter");
            await Expect(applied).ToContainTextAsync(emptyQuery);
            await Expect(empty).ToHaveTextAsync(Text("沒有符合已套用篩選條件的日誌。", "No logs match the applied filters."));
            await Expect(table).ToBeHiddenAsync();

            await keyword.FillAsync(recoveryQuery);
            await search.PressAsync("Enter");
            await recoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Expect(search).ToBeDisabledAsync();
            try
            {
                await Expect(applied).ToContainTextAsync(emptyQuery);
                await Expect(empty).ToBeVisibleAsync();
                await Expect(table).ToBeHiddenAsync();
                await CaptureAsync("pending-keeps-empty");
            }
            finally
            {
                releaseRecovery.TrySetResult();
            }

            var listError = page.Locator(".logs-load-error");
            await Expect(listError).ToContainTextAsync(Text("日誌 刷新失敗", "Logs could not be refreshed"));
            await Expect(listError).ToContainTextAsync("409");
            await Expect(listError).Not.ToContainTextAsync("PRIVATE-SYNTHETIC-SEARCH-DETAIL");
            await Expect(keyword).ToHaveValueAsync(recoveryQuery);
            await Expect(applied).ToContainTextAsync(emptyQuery);
            await search.PressAsync("Enter");
            await Expect(listError).ToHaveCountAsync(0);
            await Expect(applied).ToContainTextAsync(recoveryQuery);
            await Expect(empty).ToHaveCountAsync(0);
            var selected = table.GetByRole(AriaRole.Button, new() { Name = row.Message, Exact = true });
            await selected.PressAsync("Enter");

            var detail = page.GetByRole(AriaRole.Region, new() { Name = Text("日誌細節", "Log details"), Exact = true });
            var error = detail.GetByRole(AriaRole.Alert);
            await Expect(error).ToContainTextAsync("503");
            await Expect(error).Not.ToContainTextAsync("PRIVATE-SYNTHETIC-LOG-DETAIL");
            await Expect(detail.GetByRole(AriaRole.Button, new() { Name = Text("複製 JSON", "Copy JSON"), Exact = true })).ToHaveCountAsync(0);
            await detail.GetByRole(AriaRole.Button, new() { Name = Text("重試讀取日誌細節", "Retry log details"), Exact = true }).PressAsync("Enter");
            await Expect(error).ToHaveCountAsync(0);
            await Expect(detail).ToContainTextAsync("SYNTHETIC-EXACT-LOG-ID");
            await Expect(detail).ToContainTextAsync(Text("警告", "Warning"));
            var time = detail.Locator("time");
            var date = Text("2026/12/01 05:40:00", "2026/11/30 05:40:00");
            await Expect(time).ToHaveTextAsync(date);
            await Expect(table.Locator("time")).ToHaveTextAsync(date);
            var machineTime = await time.GetAttributeAsync("datetime");
            Assert.True(DateTimeOffset.TryParseExact(machineTime, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed));
            Assert.Equal(timestamp, parsed);
            Assert.Equal(new[] { row.Id, row.Id }, detailIds.ToArray());
            await CaptureAsync("recovered-datetime");

            async Task CaptureAsync(string scene)
            {
                Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
                await page.ScreenshotAsync(new()
                {
                    Path = Path.Combine(fixture.ArtifactDirectory, $"logs-pending-search-{scene}-{width}-{Text("zh-Hant", "en")}.png")
                });
            }
        }
        finally
        {
            releaseRecovery.TrySetResult();
            await fixture.DisposeAsync();
            await api.StopAsync();
        }

        string Text(string zh, string en) => english ? en : zh;
    }
}
