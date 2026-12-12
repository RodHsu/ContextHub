using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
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
