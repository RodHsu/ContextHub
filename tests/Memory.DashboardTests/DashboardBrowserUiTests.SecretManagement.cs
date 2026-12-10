using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Secrets_management_tabs_should_page_only_safe_metadata_and_clear_on_selection_change(bool english)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("secret-management", 1366, 768));
        var page = await context.NewPageAsync();
        const string route = "/secrets?secretManagementFixture=true";
        await LoginAndOpenAsync(page, route);
        if (english)
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
        }
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));

        var inventory = page.Locator(".domain-list-panel");
        await inventory.GetByRole(AriaRole.Row).Filter(new() { HasText = "deployment-credential" })
            .GetByRole(AriaRole.Cell).Nth(1).ClickAsync();
        var deployment = inventory.GetByRole(AriaRole.Button, new() { Name = "deployment-credential", Exact = true });
        var ssh = inventory.GetByRole(AriaRole.Button, new() { Name = "ssh-signing-authority", Exact = true });
        var selection = page.Locator(".domain-detail-panel .panel-title");
        await Expect(selection).ToHaveTextAsync("deployment-credential");
        await Expect(deployment).ToHaveAttributeAsync("aria-current", "true");
        var management = page.GetByRole(AriaRole.Region, new() { Name = Text("Credential 管理資訊", "Credential management information"), Exact = true });
        await Expect(management).ToBeVisibleAsync();

        var expiry = management.Locator(".definition-grid");
        var leases = management.GetByLabel(Text("安全租約狀態", "Safe lease status"), new() { Exact = true });
        var history = management.GetByLabel(Text("遮罩後使用歷史", "Masked usage history"), new() { Exact = true });
        await Expect(expiry).ToHaveCountAsync(0);
        await Expect(leases).ToHaveCountAsync(0);
        await Expect(history).ToHaveCountAsync(0);

        var expiryTab = management.GetByRole(AriaRole.Button, new() { Name = Text("版本期限", "Version expiry"), Exact = true });
        await expiryTab.FocusAsync();
        await expiryTab.PressAsync("Enter");
        var expiryFields = expiry.Locator("dd");
        await Expect(expiryFields.Nth(0)).ToHaveTextAsync("12");
        await Expect(expiryFields.Nth(1)).ToHaveTextAsync("4");
        await Expect(expiryFields.Nth(2)).ToHaveTextAsync("Active");
        await Expect(expiryFields.Nth(3).Locator("time")).ToBeVisibleAsync();

        await management.GetByRole(AriaRole.Button, new() { Name = Text("租約狀態", "Lease status"), Exact = true }).ClickAsync();
        var leaseRows = leases.Locator("tbody tr");
        var previous = management.GetByRole(AriaRole.Button, new() { Name = Text("上一頁", "Previous page"), Exact = true });
        var next = management.GetByRole(AriaRole.Button, new() { Name = Text("下一頁", "Next page"), Exact = true });
        await Expect(leases.GetByRole(AriaRole.Columnheader))
            .ToHaveTextAsync(english ? ["Kind", "State", "Expires", "Expired", "Used", "Remaining", "Active"]
                : ["類型", "狀態", "到期時間", "已到期", "已使用", "剩餘次數", "使用中"]);
        await Expect(leaseRows).ToHaveCountAsync(25);
        await Expect(leaseRows.First.GetByRole(AriaRole.Cell).Nth(1)).ToHaveTextAsync("Active");
        await Expect(leaseRows.First.GetByRole(AriaRole.Cell).Nth(4)).ToHaveTextAsync("1");
        await Expect(leaseRows.First.GetByRole(AriaRole.Cell).Nth(5)).ToHaveTextAsync("2");
        await Expect(previous).ToBeDisabledAsync();
        await next.ClickAsync();
        await Expect(leaseRows).ToHaveCountAsync(1);
        await Expect(leaseRows.First.GetByRole(AriaRole.Cell).Nth(1)).ToHaveTextAsync("Revoked");
        await Expect(next).ToBeDisabledAsync();
        await previous.ClickAsync();
        await Expect(leaseRows).ToHaveCountAsync(25);

        await management.GetByRole(AriaRole.Button, new() { Name = Text("使用歷史", "Usage history"), Exact = true }).ClickAsync();
        await Expect(leases).ToHaveCountAsync(0);
        var historyRows = history.Locator("tbody tr");
        await Expect(history.GetByRole(AriaRole.Columnheader)).ToHaveTextAsync(new[] { Text("操作", "Operation"), Text("時間", "Time") });
        await Expect(historyRows).ToHaveCountAsync(25);
        await Expect(historyRows.First.GetByRole(AriaRole.Cell).First).ToHaveTextAsync("Use");
        await next.ClickAsync();
        await Expect(historyRows).ToHaveCountAsync(1);
        await Expect(historyRows.First.GetByRole(AriaRole.Cell).First).ToHaveTextAsync("AddVersion");
        await Expect(next).ToBeDisabledAsync();

        await deployment.FocusAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(ssh).ToBeFocusedAsync();
        await Expect(ssh).ToHaveCSSAsync("outline-style", "solid");
        Assert.True(await ssh.EvaluateAsync<bool>(
            "element => element.matches(':focus-visible') && parseFloat(getComputedStyle(element).outlineWidth) > 0"));
        await page.Keyboard.PressAsync("Enter");
        await Expect(selection).ToHaveTextAsync("ssh-signing-authority");
        await Expect(ssh).ToBeFocusedAsync();
        await Expect(ssh).ToHaveAttributeAsync("aria-current", "true");
        await Expect(deployment).Not.ToHaveAttributeAsync("aria-current", "true");
        await Expect(management).ToBeVisibleAsync();
        await Expect(expiry).ToHaveCountAsync(0);
        await Expect(leases).ToHaveCountAsync(0);
        await Expect(history).ToHaveCountAsync(0);
        await Expect(next).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = Text("開始 Reveal", "Start reveal"), Exact = true })).ToBeDisabledAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = Text("撤銷 credential", "Revoke credential"), Exact = true })).ToBeDisabledAsync();

        await page.Keyboard.PressAsync("Shift+Tab");
        await Expect(deployment).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Space");
        await Expect(selection).ToHaveTextAsync("deployment-credential");
        await Expect(deployment).ToBeFocusedAsync();
        await Expect(deployment).ToHaveAttributeAsync("aria-current", "true");
        await Expect(history).ToHaveCountAsync(0);
        await expiryTab.ClickAsync();
        await Expect(expiryFields.Nth(0)).ToHaveTextAsync("12");

        string Text(string zh, string en) => english ? en : zh;
    }
}
