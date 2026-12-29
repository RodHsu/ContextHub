using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> ConnectivityFilterRecoveryViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(ConnectivityFilterRecoveryViewports))]
    public async Task Connectivity_filter_submits_with_enter_and_retries_the_failed_query(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("connectivity-filter-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/connectivity?domainLoad=connectivity&connectivityFilterRecovery=true", english);

        var recent = page.GetByRole(AriaRole.Region, new() { Name = Text("最近觀測", "Recent observations"), Exact = true });
        var summaries = page.GetByRole(AriaRole.Region, new() { Name = Text("摘要趨勢", "Summary trends"), Exact = true });
        await Expect(recent.Locator("tbody tr")).ToHaveCountAsync(100);
        var project = page.GetByLabel(Text("專案 ID", "Project ID"), new() { Exact = true });
        var agent = page.GetByLabel(Text("Agent 識別碼", "Agent ID"), new() { Exact = true });
        var window = page.GetByLabel(Text("時間窗", "Time window"), new() { Exact = true });
        var method = page.GetByLabel(Text("MCP 方法", "MCP method"), new() { Exact = true });
        await project.FillAsync("connectivity-test-project");
        await agent.FillAsync("stdio-bridge");
        await window.SelectOptionAsync("1");
        await method.FillAsync("tools/call");
        await method.PressAsync("Enter");

        var alert = page.GetByRole(AriaRole.Alert);
        try
        {
            await Expect(alert).ToBeVisibleAsync(new() { Timeout = 3_000 });
        }
        catch (PlaywrightException)
        {
            await CaptureAsync("enter-not-applied");
            await page.GetByRole(AriaRole.Button, new() { Name = Text("重新整理", "Refresh"), Exact = true }).ClickAsync();
            await Expect(alert).ToBeVisibleAsync();
            await CaptureAsync("generic-error-baseline");
            throw;
        }

        await Expect(alert).ToContainTextAsync("503");
        await Expect(alert).Not.ToContainTextAsync("SYNTHETIC-CONNECTIVITY-DIAGNOSTIC");
        var emptyRecent = page.GetByText(Text("目前查詢條件沒有最近觀測資料。", "No recent observations match these filters."), new() { Exact = true });
        await Expect(emptyRecent).ToBeHiddenAsync();
        var retry = alert.GetByRole(AriaRole.Button, new() { Name = Text("重試查詢", "Retry query"), Exact = true });
        var retryFilters = alert.Locator(".connectivity-retry-filters");
        await Expect(retry).ToBeFocusedAsync();
        await Expect(retryFilters).ToHaveCountAsync(0);
        await CaptureAsync("query-failure");

        await method.FillAsync("tools/list");
        try
        {
            await Expect(retryFilters).ToContainTextAsync("tools/call", new() { Timeout = 3_000 });
        }
        catch
        {
            await CaptureAsync("missing-original-filters");
            throw;
        }
        await Expect(retryFilters).ToContainTextAsync("connectivity-test-project");
        await Expect(retryFilters).ToContainTextAsync("stdio-bridge");
        await Expect(retryFilters).ToContainTextAsync(Text("1 小時", "1 hour"));
        await Expect(retryFilters).Not.ToContainTextAsync("tools/list");
        await Expect(retry).ToHaveAttributeAsync("aria-describedby", "connectivity-retry-filters");
        await CaptureAsync("original-filters");
        await retry.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = Text("摘要趨勢", "Summary trends"), Exact = true })).ToBeFocusedAsync();
        await Expect(recent.Locator("tbody tr")).ToHaveCountAsync(34);
        await Expect(recent.Locator("tbody tr").Last).ToContainTextAsync("browser-test-100");
        await Expect(recent.Locator("tbody")).Not.ToContainTextAsync("tools/list");
        await Expect(summaries.Locator("tbody tr")).ToHaveCountAsync(3);
        await Expect(project).ToHaveValueAsync("connectivity-test-project");
        await Expect(method).ToHaveValueAsync("tools/call");
        await Expect(agent).ToHaveValueAsync("stdio-bridge");
        await Expect(window).ToHaveValueAsync("1");
        await CaptureAsync("filtered-readback");

        await method.FillAsync("unknown/synthetic-method");
        await method.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(emptyRecent).ToBeVisibleAsync();

        await method.FillAsync(string.Empty);
        await page.GetByRole(AriaRole.Button, new() { Name = Text("重新整理", "Refresh"), Exact = true }).ClickAsync();
        await Expect(recent.Locator("tbody tr")).ToHaveCountAsync(100);

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var fileName = $"connectivity-filter-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, fileName) });
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
            if (scene is "query-failure" or "original-filters" or "filtered-readback")
            {
                var panelsFit = await page.Locator(".connectivity-page-body").EvaluateAsync<bool>("""
                    body => {
                        const panels = [...body.children].filter(panel => panel.getClientRects().length);
                        return panels.every((panel, index) => panel.scrollHeight <= panel.clientHeight + 1 &&
                            (index === 0 || panel.getBoundingClientRect().top >= panels[index - 1].getBoundingClientRect().bottom - 1));
                    }
                    """);
                panelsFit.Should().BeTrue();
            }
        }
    }
}
