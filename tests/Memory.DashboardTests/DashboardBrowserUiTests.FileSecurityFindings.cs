using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(1366, 768)]
    [InlineData(390, 844)]
    public async Task File_Security_Findings_Should_Read_And_Page_Only_The_Visible_Version(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-security-findings", width, height));
        var page = await context.NewPageAsync();
        await OpenFileSecurityFindingsFixtureAsync(page, "true");

        var table = page.GetByRole(AriaRole.Table, new() { Name = "安全發現明細", Exact = true });
        var read = page.GetByRole(AriaRole.Button, new() { Name = "讀取安全發現", Exact = true });
        var next = page.GetByRole(AriaRole.Button, new() { Name = "下一頁發現", Exact = true });
        var previous = page.GetByRole(AriaRole.Button, new() { Name = "上一頁發現", Exact = true });
        await Expect(read).ToBeEnabledAsync();
        await Expect(table).ToHaveCountAsync(0);

        await read.ClickAsync();
        await Expect(table.GetByText("PolicyViolation", new() { Exact = true }).First).ToBeVisibleAsync();
        await Expect(table.Locator("tbody tr")).ToHaveCountAsync(25);
        await Expect(table.GetByText("ContentTypeMismatch", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(previous).ToBeDisabledAsync();
        await next.ClickAsync();

        await Expect(table.GetByText("ContentTypeMismatch", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(table.Locator("tbody tr")).ToHaveCountAsync(1);
        await Expect(table.GetByRole(AriaRole.Cell, new() { Name = "Low", Exact = true })).ToBeVisibleAsync();
        await Expect(table.GetByRole(AriaRole.Cell, new() { Name = "Resolved", Exact = true })).ToBeVisibleAsync();
        await Expect(next).ToBeDisabledAsync();
        await previous.ClickAsync();
        await Expect(table.GetByText("PolicyViolation", new() { Exact = true }).First).ToBeVisibleAsync();

        await page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^檢視 v1 ") }).ClickAsync();
        await Expect(page.GetByText("v1 （固定版本）", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(table).ToHaveCountAsync(0);
        await read.ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status).Filter(new() { HasText = "這一頁沒有安全發現" }))
            .ToHaveTextAsync("這一頁沒有安全發現");
        await Expect(table.GetByText("PolicyViolation", new() { Exact = true })).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task File_Security_Findings_Should_Keep_Unavailable_Distinct_From_An_Empty_Page()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-security-findings-unavailable", 1366, 768));
        var page = await context.NewPageAsync();
        await OpenFileSecurityFindingsFixtureAsync(page, "unavailable");

        await page.GetByRole(AriaRole.Button, new() { Name = "讀取安全發現", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert).GetByText("目前無法讀取安全發現", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(page.GetByText("這一頁沒有安全發現", new() { Exact = false })).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "安全發現明細", Exact = true })).ToHaveCountAsync(0);
    }

    private async Task OpenFileSecurityFindingsFixtureAsync(IPage page, string mode)
    {
        await LoginAndOpenAsync(page, "/files?fileDownloadFixture=true");
        await page.GotoAsync(new Uri(_fixture.BaseUri, $"/files?fileDownloadFixture=true&fileSecurityFindingsFixture={mode}").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        await page.Locator(".dashboard-scope-bar select").SelectOptionAsync("dashboard-test");
        await page.GetByRole(AriaRole.Button, new() { Name = "release-evidence.pdf", Exact = true }).ClickAsync();
    }
}
