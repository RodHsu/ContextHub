using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Fact]
    public async Task File_Deletion_Should_Recover_The_Original_Request_And_Refresh_The_Current_Project()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-delete-replay", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/files?fileDeleteFixture=true");

        var project = page.Locator(".dashboard-scope-bar select");
        await project.SelectOptionAsync("dashboard-test");
        var file = page.GetByRole(AriaRole.Button, new() { Name = "release-evidence.pdf", Exact = true });
        await file.ClickAsync();
        var panel = page.Locator("#managed-file-delete");
        var prepare = panel.GetByRole(AriaRole.Button, new() { Name = "準備刪除", Exact = true });
        await Expect(prepare).ToBeVisibleAsync();

        await page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^檢視 v1 ") }).ClickAsync();
        await Expect(prepare).ToHaveCountAsync(0);
        await file.ClickAsync();
        await prepare.ClickAsync();

        var reason = panel.GetByLabel("刪除原因（不要輸入秘密）");
        var submit = panel.GetByRole(AriaRole.Button, new() { Name = "確認邏輯刪除", Exact = true });
        await Expect(reason).ToHaveAttributeAsync("required", "");
        await Expect(reason).ToHaveAttributeAsync("maxlength", "1000");
        await Expect(panel).ToContainTextAsync("release-evidence.pdf");
        await reason.FillAsync("Synthetic deletion request with a lost response.");
        await submit.ClickAsync();

        var status = page.Locator("#managed-file-delete-status");
        var recovery = page.Locator("[data-managed-file-delete-recovery]");
        await Expect(panel.GetByRole(AriaRole.Button, new() { Name = "重試同一筆刪除", Exact = true })).ToBeEnabledAsync();
        await project.SelectOptionAsync("dashboard-test-secondary");
        await file.ClickAsync();
        await Expect(prepare).ToHaveCountAsync(0);
        await Expect(recovery).ToHaveCountAsync(0);

        await project.SelectOptionAsync("dashboard-test");
        await Expect(file).ToHaveCountAsync(0);
        await recovery.GetByRole(AriaRole.Button, new() { Name = "重試同一筆刪除", Exact = true }).ClickAsync();
        await Expect(status).ToContainTextAsync("已確認檔案及其所有版本已邏輯刪除");
        await Expect(file).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "security-review.zip", Exact = true })).ToBeVisibleAsync();

        await project.SelectOptionAsync("dashboard-test-secondary");
        await file.ClickAsync();
        await Expect(prepare).ToHaveCountAsync(0);
        await Expect(status).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task File_Deletion_Should_Keep_A_File_With_A_Legal_Hold_In_The_List()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-delete-hold", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/files?fileDeleteFixture=true");
        await page.Locator(".dashboard-scope-bar select").SelectOptionAsync("dashboard-test");

        var file = page.GetByRole(AriaRole.Button, new() { Name = "security-review.zip", Exact = true });
        await file.ClickAsync();
        var panel = page.Locator("#managed-file-delete");
        await panel.GetByRole(AriaRole.Button, new() { Name = "準備刪除", Exact = true }).ClickAsync();
        await panel.GetByLabel("刪除原因（不要輸入秘密）").FillAsync("Synthetic retention verification.");
        await panel.GetByRole(AriaRole.Button, new() { Name = "確認邏輯刪除", Exact = true }).ClickAsync();

        await Expect(page.Locator("#managed-file-delete-status")).ToContainTextAsync("保留");
        await Expect(file).ToBeVisibleAsync();
    }
}
