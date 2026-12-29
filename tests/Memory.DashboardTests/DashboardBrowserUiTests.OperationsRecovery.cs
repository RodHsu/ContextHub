using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> OperationsStatusSearchViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(OperationsStatusSearchViewports))]
    public async Task Operations_search_matches_rendered_status_and_keeps_raw_codes(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("operations-status-search", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/operations?operationsRecovery=true", english);
        var search = page.GetByRole(AriaRole.Searchbox, new() { Name = english ? "Search this page" : "搜尋目前畫面" });
        var projections = page.Locator(".operations-projection-table");
        var rows = projections.Locator("tbody tr");
        var incremental = page.Locator(".operations-path-card").First;
        var service = page.Locator(".operations-service-list > article");
        var staleLabel = english ? "Stale / degraded" : "過期／降級";
        var retryLabel = english ? "Retry scheduled" : "已排程重試";

        await Expect(rows).ToHaveCountAsync(500);
        await search.FillAsync(staleLabel);
        await Expect(rows).Not.ToHaveCountAsync(500);
        await RecordInventoryLoadAsync(page, "operations-status", width, english, await rows.CountAsync(), "localized-projection-search");
        await Expect(rows).ToHaveCountAsync(250);
        await Expect(rows.Last).ToContainTextAsync("LOAD-PROJECTION-499");
        await search.FillAsync("stale degraded");
        await Expect(rows).ToHaveCountAsync(250);

        await search.FillAsync(retryLabel);
        await Expect(incremental.Locator(".operations-run-row")).ToHaveCountAsync(1);
        await Expect(incremental.Locator(".operations-run-row")).ToContainTextAsync("projection-retry");
        await search.FillAsync("RetryScheduled");
        await Expect(incremental.Locator(".operations-run-row")).ToHaveCountAsync(1);

        await search.FillAsync(english ? "Degraded" : "降級");
        await Expect(service).ToHaveCountAsync(1);
        await Expect(service).ToContainTextAsync(english ? "Degraded" : "降級");
        await search.FillAsync(english ? "Worker" : "背景工作器");
        await Expect(service).ToHaveCountAsync(1);

        await search.FillAsync("NO-MATCH-OPERATIONS-123");
        await Expect(projections.GetByRole(AriaRole.Status)).ToHaveTextAsync(english ? "No loaded projections match this search." : "已載入的投影中沒有符合搜尋條件的項目。");
        await Expect(projections.GetByRole(AriaRole.Table)).ToHaveCountAsync(0);
        await Expect(incremental.Locator(".panel-heading-row .status-badge")).ToHaveTextAsync(retryLabel);
        await Expect(search).ToBeFocusedAsync();
        await RecordInventoryLoadAsync(page, "operations-status", width, english, 0, "confirmed-no-match");

        await search.ClearAsync();
        await Expect(rows).ToHaveCountAsync(500);
        await Expect(rows.Last).ToContainTextAsync("LOAD-PROJECTION-500");
        await Expect(rows.Last.Locator("time").First).ToHaveTextAsync(new Regex(@"^\d{4}/\d{2}/\d{2}"));
        await page.ReloadAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive=true]")).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Expect(rows).ToHaveCountAsync(500);
        await search.FillAsync(staleLabel);
        await Expect(rows).ToHaveCountAsync(250);
        await RecordInventoryLoadAsync(page, "operations-status", width, english, 250, "localized-search-after-reload");
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Operations_can_filter_500_projections_and_recover_the_verified_scope(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("operations-projection-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/operations?operationsRecovery=true", english);
        var region = page.Locator(".operations-projection-table .table-scroll-shell");
        var rows = region.Locator("tbody tr");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "刷新", Exact = true });
        var search = page.GetByRole(AriaRole.Searchbox, new() { Name = english ? "Search this page" : "搜尋目前畫面" });
        var projectSelect = page.Locator(".operations-page-body .dashboard-scope-bar").GetByRole(AriaRole.Combobox);
        var result = page.Locator(".operations-authority-grid article").First.Locator("strong");
        var lastProject = $"LOAD-PROJECTION-500-跨部門-{new string('W', 64)}";
        await Expect(rows).ToHaveCountAsync(500);
        await Expect(rows.First.Locator("time").First).ToHaveTextAsync(new Regex(@"^\d{4}/\d{2}/\d{2}"));
        await Expect(result).ToHaveTextAsync("100");
        await refresh.PressAsync("Enter");
        var degraded = page.Locator(".dashboard-async-state-degraded");
        await Expect(degraded).ToBeVisibleAsync();
        await CaptureAsync("refresh-failure");
        await Expect(degraded).Not.ToContainTextAsync("PRIVATE-OPERATIONS-DIAGNOSTIC", new() { Timeout = 2_000 });
        await Expect(rows).ToHaveCountAsync(500);
        await refresh.PressAsync("Enter");
        await Expect(result).ToHaveTextAsync("300");
        await Expect(degraded).ToHaveCountAsync(0);

        await region.ScrollIntoViewIfNeededAsync();
        await region.FocusAsync();
        await Expect(region).ToBeFocusedAsync();
        await region.PressAsync("Control+End");
        await page.WaitForFunctionAsync("""
            () => {
                const region = document.querySelector(".operations-projection-table .table-scroll-shell");
                const row = region?.querySelector("tbody tr:last-child");
                if (!row || region.scrollTop <= 0) return false;
                const container = region.getBoundingClientRect();
                const last = row.getBoundingClientRect();
                return last.top < container.bottom && last.bottom > container.top;
            }
            """, null, new() { Timeout = 5_000 });
        await search.FillAsync("LOAD-PROJECTION-500");
        await Expect(rows).ToHaveCountAsync(1);
        var link = rows.First.GetByRole(AriaRole.Link);
        var url = new Uri(_fixture.BaseUri, (await link.GetAttributeAsync("href"))!);
        QueryHelpers.ParseQuery(url.Query)["projectId"].ToString().Should().Be(lastProject);
        await link.FocusAsync();
        await Expect(link).ToBeFocusedAsync();
        await projectSelect.SelectOptionAsync(lastProject);
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(projectSelect).ToHaveValueAsync(lastProject);
        await Expect(page.Locator("[data-usage-metric=readyObjectCount]")).ToHaveTextAsync("46");
        await Expect(page.Locator("#managed-file-assessments .metric-strip strong").First).ToHaveTextAsync("37");
        await CaptureAsync("last-project");

        await refresh.PressAsync("Enter");
        await Expect(page.Locator(".dashboard-async-state-error")).ToBeVisibleAsync();
        await Expect(rows).ToHaveCountAsync(0);
        await Expect(page.Locator("#managed-file-usage")).ToHaveCountAsync(0);
        await Expect(page.Locator("#managed-file-assessments")).ToHaveCountAsync(0);
        await CaptureAsync("permission-denied");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Retry" : "重試", Exact = true }).PressAsync("Enter");
        await Expect(result).ToHaveTextAsync("600");
        await Expect(rows).ToHaveCountAsync(500);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);
        await search.FillAsync("LOAD-PROJECTION-500");
        await Expect(rows).ToHaveCountAsync(1);
        await rows.First.GetByRole(AriaRole.Link).PressAsync("Enter");
        await page.WaitForURLAsync(candidate => new Uri(candidate).AbsolutePath == "/project-information");
        QueryHelpers.ParseQuery(new Uri(page.Url).Query)["projectId"].ToString().Should().Be(lastProject);

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var name = $"operations-projection-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, name) });
        }
    }
}
