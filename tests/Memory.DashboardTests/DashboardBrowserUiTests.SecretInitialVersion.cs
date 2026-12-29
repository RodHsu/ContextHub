using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Secrets_initial_version_requires_file_review_and_refreshes_inventory_without_retrying(bool uncertainResult)
    {
        const string fileName = "synthetic-credential-fixture.bin";
        var secretName = uncertainResult ? "browser-secret-first-version-uncertain" : "browser-secret-first-version";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("secret-initial-version", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/secrets?secretInitialVersionFixture=true");

        var inventory = page.Locator(".domain-list-panel");
        var selectSecret = inventory.GetByRole(AriaRole.Button, new() { Name = secretName, Exact = true });
        var row = inventory.GetByRole(AriaRole.Row).Filter(new()
        {
            Has = page.GetByRole(AriaRole.Button, new() { Name = secretName, Exact = true })
        });
        var versionCell = row.GetByRole(AriaRole.Cell).Nth(3);
        var revisionCell = row.GetByRole(AriaRole.Cell).Nth(4);
        var start = page.GetByRole(AriaRole.Button, new() { Name = "上傳第一版", Exact = true });
        var file = page.GetByLabel("憑證檔案", new() { Exact = true });
        var password = page.GetByLabel("目前帳號密碼", new() { Exact = true });
        var submit = page.GetByRole(AriaRole.Button, new() { Name = "驗證並匯入", Exact = true });

        await selectSecret.ClickAsync();
        await Expect(versionCell).ToHaveTextAsync("-");
        await Expect(revisionCell).ToHaveTextAsync("1");
        await ReviewAsync();
        await password.FillAsync("synthetic-fixture-password");
        await page.GetByRole(AriaRole.Button, new() { Name = "取消", Exact = true }).ClickAsync();
        await Expect(password).ToHaveCountAsync(0);
        await Expect(file).Not.ToBeVisibleAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "刷新", Exact = true }).ClickAsync();
        await Expect(versionCell).ToHaveTextAsync("-");
        await selectSecret.ClickAsync();
        await ReviewAsync();
        await Expect(password).ToHaveValueAsync(string.Empty);
        await password.FillAsync("synthetic-fixture-password");
        await submit.ClickAsync();

        if (uncertainResult)
        {
            await Expect(page.GetByText("無法確認版本是否已建立")).ToBeVisibleAsync();
            await Expect(submit).ToHaveCountAsync(0);
            await Expect(password).ToHaveCountAsync(0);
            await Expect(versionCell).ToHaveTextAsync("-");
            await page.GetByRole(AriaRole.Button, new() { Name = "重新讀取台帳", Exact = true }).ClickAsync();
        }

        await Expect(row).ToHaveCountAsync(1);
        await Expect(versionCell).ToHaveTextAsync("1");
        await Expect(revisionCell).ToHaveTextAsync("2");
        await Expect(start.And(page.Locator(":enabled"))).ToHaveCountAsync(0);
        await Expect(password).ToHaveCountAsync(0);
        await Expect(file).Not.ToBeVisibleAsync();
        await Expect(inventory.GetByText(fileName, new() { Exact = true })).ToHaveCountAsync(0);

        async Task ReviewAsync()
        {
            await start.ClickAsync();
            await Expect(password).ToHaveCountAsync(0);
            await Expect(file).ToBeVisibleAsync();
            await file.SetInputFilesAsync(new FilePayload { Name = fileName, MimeType = "application/octet-stream", Buffer = [0x00, 0x0a, 0x80, 0xff] });
            await page.GetByRole(AriaRole.Button, new() { Name = "確認匯入資料", Exact = true }).ClickAsync();
            await Expect(password).ToHaveAttributeAsync("type", "password");
            await Expect(page.Locator("#secret-initial-version-heading ~ form dt").Filter(new() { HasText = "密鑰" })).ToBeVisibleAsync();
            await Expect(page.Locator("#secret-initial-version-heading ~ form dd").GetByText(secretName, new() { Exact = true })).ToBeVisibleAsync();
        }
    }
}
