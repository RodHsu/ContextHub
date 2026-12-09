using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(1366, 768)]
    [InlineData(390, 844)]
    public async Task Memories_Should_Select_And_Read_Different_Items_With_Enter_And_Space(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("memory-keyboard", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/memories?uiProfile=dense");

        var table = page.Locator(".memories-table");
        var titles = table.GetByRole(AriaRole.Button);
        await Expect(titles).ToHaveCountAsync(12);
        await titles.First.FocusAsync();

        foreach (var (index, key) in new[] { (1, "Enter"), (3, "Space") })
        {
            await page.Keyboard.PressAsync("Tab");
            if (index == 3)
            {
                await page.Keyboard.PressAsync("Tab");
            }

            var title = $"Dense Memory Item {index:00} With Long Title For Responsive Layout Validation";
            var select = table.GetByRole(AriaRole.Button, new() { Name = title, Exact = true });
            await Expect(select).ToBeFocusedAsync();
            (await select.EvaluateAsync<bool>("element => element.matches(':focus-visible') && getComputedStyle(element).outlineStyle !== 'none'"))
                .Should().BeTrue("keyboard selection needs a visible focus indicator");
            await page.Keyboard.PressAsync(key);

            await Expect(page.Locator(".memories-table tr.selected-row .memories-select-button")).ToHaveTextAsync(title);
            var reader = page.Locator(".memory-detail-content-block");
            await Expect(reader).ToContainTextAsync($"Dense memory {index:00} line 1:");
            await Expect(reader).Not.ToContainTextAsync($"Dense memory {(index == 1 ? 3 : 1):00} line 1:");
            await reader.ScrollIntoViewIfNeededAsync();
            await Expect(reader).ToBeVisibleAsync();
            (await reader.EvaluateAsync<string>("element => getComputedStyle(element).userSelect")).Should().NotBe("none");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Memory_search_and_detail_failures_should_allow_retry_without_reloading(bool english)
    {
        const string route = "/memories?memoryReadRecoveryFixture=true";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("memory-read-recovery", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, route);
        if (english)
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator(".page-viewport")).ToHaveAttributeAsync("lang", "en");
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
            await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        }

        var main = page.GetByRole(AriaRole.Main);
        var query = main.GetByLabel(english ? "Keyword" : "關鍵字", new() { Exact = true });
        await query.FillAsync("synthetic search");
        await main.GetByRole(AriaRole.Button, new() { Name = english ? "Search" : "查詢", Exact = true }).ClickAsync();
        await Expect(main.GetByText(english ? "Could not load memories" : "無法載入記憶清單", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(main.Locator(".memories-table")).ToHaveCountAsync(0);

        await main.GetByRole(AriaRole.Button, new() { Name = english ? "Retry" : "重試", Exact = true }).ClickAsync();
        await Expect(query).ToHaveValueAsync("synthetic search");
        var firstResult = main.Locator(".memories-select-button").First;
        await firstResult.ClickAsync();
        await Expect(main.GetByRole(AriaRole.Alert)).ToContainTextAsync(english ? "Could not load the memory" : "無法讀取記憶內容");
        await firstResult.ClickAsync();
        await Expect(main.Locator(".memory-detail-content-block")).ToBeVisibleAsync();
        await Expect(main.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
    }

}
