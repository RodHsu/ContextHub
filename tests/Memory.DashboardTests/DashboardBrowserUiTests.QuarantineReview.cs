using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(1366, 768)]
    [InlineData(390, 844)]
    public async Task File_Quarantine_Review_Should_Read_The_Selected_Version_And_Clear_On_File_And_Project_Changes(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-quarantine-review", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/files?quarantineReviewFixture=true");

        var project = page.Locator(".dashboard-scope-bar select");
        await project.SelectOptionAsync("dashboard-test");
        await Expect(project).ToHaveValueAsync("dashboard-test");

        var review = page.Locator("#quarantine-review");
        var status = review.GetByText("已確認有核准的重掃待辦。", new() { Exact = true });
        var readyFile = page.GetByRole(AriaRole.Button, new() { Name = "release-evidence.pdf", Exact = true });
        var quarantinedFile = page.GetByRole(AriaRole.Button, new() { Name = "security-review.zip", Exact = true });
        await readyFile.ClickAsync();
        await Expect(review).ToHaveCountAsync(0);

        await quarantinedFile.ClickAsync();
        var read = review.GetByRole(AriaRole.Button, new() { Name = "讀取隔離覆核狀態", Exact = true });
        await Expect(read).ToBeEnabledAsync();
        await Expect(status).ToHaveCountAsync(0);
        await read.ClickAsync();
        await Expect(status).ToBeVisibleAsync();

        await readyFile.ClickAsync();
        await Expect(review).ToHaveCountAsync(0);
        await quarantinedFile.ClickAsync();
        await Expect(read).ToBeEnabledAsync();
        await Expect(status).ToHaveCountAsync(0);
        await read.ClickAsync();
        await Expect(status).ToBeVisibleAsync();

        await project.SelectOptionAsync("dashboard-test-secondary");
        await Expect(project).ToHaveValueAsync("dashboard-test-secondary");
        await Expect(status).ToHaveCountAsync(0);
    }
}
