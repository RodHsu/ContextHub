using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(320, 700)]
    [InlineData(390, 844)]
    [InlineData(768, 1024)]
    [InlineData(1024, 768)]
    [InlineData(1440, 900)]
    public async Task Logs_500_backing_records_should_search_past_the_50_row_result_cap(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport($"log-load-{width}", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/logs?logLoad=500");

        await CheckAsync("zh-Hant", "關鍵字", "查詢", "複製 JSON");
        var interactiveShell = page.Locator(".dashboard-shell[data-dashboard-interactive='true']");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
        await Expect(interactiveShell).ToBeVisibleAsync(new() { Timeout = 20_000 });
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/logs?logLoad=500").ToString());
        await Expect(interactiveShell).ToBeVisibleAsync(new() { Timeout = 20_000 });
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await CheckAsync("en", "Keyword", "Search", "Copy JSON");

        async Task CheckAsync(string language, string keywordLabel, string searchLabel, string copyLabel)
        {
            var results = page.Locator(".logs-select-button");
            await Expect(results).ToHaveCountAsync(50);
            await Expect(results.First).ToContainTextAsync("LOAD-LOG-001");
            await Expect(results.Last).ToContainTextAsync("LOAD-LOG-050");
            await Expect(page.GetByRole(AriaRole.Button, new() { NameRegex = new("^LOAD-LOG-500") })).ToHaveCountAsync(0);
            await AssertLogLoadPageFitsAsync(page, width);
            await SaveLogLoadScreenshotAsync(page, $"log-load-{width}-{language}-list");

            var input = page.GetByLabel(keywordLabel, new() { Exact = true });
            var search = page.GetByRole(AriaRole.Button, new() { Name = searchLabel, Exact = true });
            await input.FillAsync("LOAD-LOG-500");
            await input.PressAsync("Enter");
            try
            {
                await Expect(results).ToHaveCountAsync(1, new() { Timeout = 3_000 });
            }
            catch
            {
                await SaveLogLoadScreenshotAsync(page, $"log-load-{width}-{language}-enter-baseline");
                throw;
            }
            await Expect(results).ToHaveCountAsync(1);
            await Expect(results.First).ToContainTextAsync("LOAD-LOG-500");
            await results.First.ClickAsync();
            var detail = page.GetByRole(AriaRole.Region, new() { Name = language == "en" ? "Log details" : "日誌細節", Exact = true });
            await Expect(detail.GetByText("LOAD-DETAIL-500", new() { Exact = false })).ToBeVisibleAsync();
            await Expect(detail.GetByRole(AriaRole.Button, new() { Name = copyLabel, Exact = true })).ToBeVisibleAsync();
            await AssertLogLoadPageFitsAsync(page, width);
            await SaveLogLoadScreenshotAsync(page, $"log-load-{width}-{language}-detail");

            // The search API returns only the latest 50. Search and detail readback cover
            // the oldest backing record without changing the cap or claiming pagination.
            await input.FillAsync("DO-NOT-MATCH-SYNTHETIC-LOGS");
            await input.PressAsync("Enter");
            await Expect(results).ToHaveCountAsync(0);
            var empty = page.Locator(".logs-search-status[role=status] .logs-empty-result");
            await Expect(empty).ToHaveTextAsync(language == "en" ? "No logs match the applied filters." : "沒有符合已套用篩選條件的日誌。");
            await Expect(page.Locator(".logs-table-shell")).ToBeHiddenAsync();
            await Expect(detail.GetByRole(AriaRole.Button, new() { Name = copyLabel, Exact = true })).ToHaveCountAsync(0);
            await AssertLogLoadPageFitsAsync(page, width);
            await SaveLogLoadScreenshotAsync(page, $"log-load-{width}-{language}-empty");
            await input.FillAsync(string.Empty);
            await input.PressAsync("Tab");
            await search.ClickAsync();
            await Expect(results).ToHaveCountAsync(50);
            await Expect(empty).ToHaveCountAsync(0);
        }
    }

    private async Task SaveLogLoadScreenshotAsync(IPage page, string name)
    {
        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"{name}.png") });
    }

    private static async Task AssertLogLoadPageFitsAsync(IPage page, int width)
    {
        var metrics = await page.EvaluateAsync<int[]>(
            """
            () => {
                const documentRoot = document.documentElement;
                const main = document.querySelector('main.content');
                const scroller = document.querySelector('.logs-table-shell');
                return [innerWidth, documentRoot.scrollWidth - documentRoot.clientWidth,
                    main ? main.scrollWidth - main.clientWidth : -1,
                    scroller ? scroller.tabIndex : -1];
            }
            """);
        metrics[0].Should().Be(width);
        metrics[1].Should().BeInRange(0, 1);
        metrics[2].Should().BeInRange(0, 1);
        metrics[3].Should().Be(0, "the wide table must be keyboard-scrollable inside its own region");
    }
}
