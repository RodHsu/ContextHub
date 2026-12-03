using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(1366, 768)]
    [InlineData(390, 844)]
    public async Task File_Name_Search_Should_Page_Project_Results_And_Restore_Inventory(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-name-search", width, height));
        var page = await context.NewPageAsync();
        await OpenFileNameSearchFixtureAsync(page, "true");

        var firstInventoryFile = page.GetByRole(AriaRole.Button, new() { Name = "inventory-file-01.txt", Exact = true });
        var firstMatch = page.GetByRole(AriaRole.Button, new() { Name = "project-report-01.txt", Exact = true });
        var lastMatchOnFirstPage = page.GetByRole(AriaRole.Button, new() { Name = "project-report-25.txt", Exact = true });
        var onlyMatchOnSecondPage = page.GetByRole(AriaRole.Button, new() { Name = "project-report-26.txt", Exact = true });
        var input = page.GetByLabel("專案檔名", new() { Exact = true });
        var submit = page.GetByRole(AriaRole.Button, new() { Name = "搜尋專案檔案", Exact = true });
        var clear = page.GetByRole(AriaRole.Button, new() { Name = "清除專案搜尋", Exact = true });
        var next = page.GetByRole(AriaRole.Button, new() { Name = "下一頁檔案", Exact = true });
        var previous = page.GetByRole(AriaRole.Button, new() { Name = "上一頁檔案", Exact = true });

        await Expect(firstInventoryFile).ToBeVisibleAsync();
        await Expect(firstMatch).ToHaveCountAsync(0);
        await input.FillAsync("PROJECT-REPORT");
        await input.PressAsync("Enter");

        await Expect(firstMatch).ToBeVisibleAsync();
        await Expect(lastMatchOnFirstPage).ToBeVisibleAsync();
        await Expect(onlyMatchOnSecondPage).ToHaveCountAsync(0);
        await Expect(firstInventoryFile).ToHaveCountAsync(0);
        await next.ClickAsync();

        await Expect(onlyMatchOnSecondPage).ToBeVisibleAsync();
        await Expect(firstMatch).ToHaveCountAsync(0);
        await Expect(next).ToBeDisabledAsync();
        await previous.ClickAsync();
        await Expect(firstMatch).ToBeVisibleAsync();
        await Expect(previous).ToBeDisabledAsync();

        await input.FillAsync("no-synthetic-filename-match");
        await submit.ClickAsync();
        await Expect(page.GetByText("這一頁沒有符合的檔案", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(firstMatch).ToHaveCountAsync(0);
        await Expect(firstInventoryFile).ToHaveCountAsync(0);

        await clear.ClickAsync();
        await Expect(input).ToHaveValueAsync("");
        await Expect(firstInventoryFile).ToBeVisibleAsync();
        await Expect(firstMatch).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task File_Name_Search_Should_Show_Unsupported_Service_And_Allow_Returning_To_Inventory()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-name-search-unsupported", 1366, 768));
        var page = await context.NewPageAsync();
        await OpenFileNameSearchFixtureAsync(page, "unsupported");

        var firstInventoryFile = page.GetByRole(AriaRole.Button, new() { Name = "inventory-file-01.txt", Exact = true });
        await Expect(firstInventoryFile).ToBeVisibleAsync();
        await page.GetByLabel("專案檔名", new() { Exact = true }).FillAsync("PROJECT-REPORT");
        await page.GetByRole(AriaRole.Button, new() { Name = "搜尋專案檔案", Exact = true }).ClickAsync();

        await Expect(page.GetByRole(AriaRole.Alert).GetByText("目前服務未提供專案檔名搜尋", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(firstInventoryFile).ToHaveCountAsync(0);

        await page.GetByRole(AriaRole.Button, new() { Name = "清除專案搜尋", Exact = true }).ClickAsync();
        await Expect(firstInventoryFile).ToBeVisibleAsync();
    }

    private async Task OpenFileNameSearchFixtureAsync(IPage page, string mode)
    {
        await LoginAndOpenAsync(page, "/files?fileDownloadFixture=true");
        await page.GotoAsync(new Uri(_fixture.BaseUri, $"/files?fileNameSearchFixture={mode}").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        await page.Locator(".dashboard-scope-bar select").SelectOptionAsync("dashboard-test");
    }
}
