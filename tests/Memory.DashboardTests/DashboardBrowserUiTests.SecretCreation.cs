using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Secrets_metadata_creation_requires_review_and_refreshes_inventory_without_retrying(bool uncertainResult)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("secret-create", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/secrets?secretCreateFixture=true");

        var inventory = page.Locator(".domain-list-panel");
        var start = page.GetByRole(AriaRole.Button, new() { Name = "新增 Secret", Exact = true });
        var password = page.GetByLabel("目前帳號密碼", new() { Exact = true });
        var submit = page.GetByRole(AriaRole.Button, new() { Name = "驗證並建立", Exact = true });
        var cancel = page.GetByRole(AriaRole.Button, new() { Name = "取消", Exact = true });

        const string cancelledName = "browser-secret-cancelled";
        await ReviewAsync(cancelledName);
        await password.FillAsync("synthetic-fixture-password");
        await cancel.ClickAsync();
        await Expect(password).ToHaveCountAsync(0);
        await Expect(inventory.GetByText(cancelledName, new() { Exact = true })).ToHaveCountAsync(0);

        var destinationName = uncertainResult ? "browser-secret-uncertain" : "browser-secret-confirmed";
        await ReviewAsync(destinationName);
        await Expect(password).ToHaveValueAsync(string.Empty);
        await password.FillAsync("synthetic-fixture-password");
        await submit.ClickAsync();

        if (uncertainResult)
        {
            await Expect(page.GetByText("無法確認是否已建立")).ToBeVisibleAsync();
            await Expect(submit).ToHaveCountAsync(0);
            await Expect(password).ToHaveCountAsync(0);
            await Expect(inventory.GetByText(destinationName, new() { Exact = true })).ToHaveCountAsync(0);
            await page.GetByRole(AriaRole.Button, new() { Name = "重新讀取台帳", Exact = true }).ClickAsync();
        }

        var row = inventory.GetByRole(AriaRole.Row).Filter(new() { HasText = destinationName });
        await Expect(row).ToHaveCountAsync(1);
        await Expect(row.GetByRole(AriaRole.Cell).Nth(1)).ToHaveTextAsync("ApiToken");
        await Expect(row.GetByRole(AriaRole.Cell).Nth(3)).ToHaveTextAsync("-");
        await Expect(password).ToHaveCountAsync(0);
        await Expect(inventory.GetByText(cancelledName, new() { Exact = true })).ToHaveCountAsync(0);

        async Task ReviewAsync(string name)
        {
            await start.ClickAsync();
            await Expect(password).ToHaveCountAsync(0);
            await page.GetByLabel("名稱", new() { Exact = true }).FillAsync(name);
            await page.GetByLabel("類型", new() { Exact = true }).SelectOptionAsync("ApiToken");
            await page.GetByRole(AriaRole.Button, new() { Name = "確認建立資料", Exact = true }).ClickAsync();
            await Expect(page.GetByText(name, new() { Exact = true })).ToBeVisibleAsync();
            await Expect(page.Locator("section[aria-labelledby='secret-create-heading'] .definition-grid dd").First).ToHaveTextAsync("default");
            await Expect(password).ToHaveAttributeAsync("type", "password");
        }
    }
}
