using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(375, 812, true)]
    [InlineData(1440, 900, false)]
    [InlineData(1440, 900, true)]
    public async Task Secrets_management_tabs_should_page_only_safe_metadata_and_clear_on_selection_change(int width, int height, bool english)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("secret-management", width, height));
        var page = await context.NewPageAsync();
        const string route = "/secrets?secretManagementFixture=true&secretManagementRecovery=true";
        await LoginAndOpenAsync(page, route);
        if (english)
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
        }
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true", new() { Timeout = 20_000 });

        var inventory = page.Locator(".domain-list-panel");
        await inventory.GetByRole(AriaRole.Row).Filter(new() { HasText = "deployment-credential" })
            .GetByRole(AriaRole.Cell).Nth(1).ClickAsync();
        var deployment = inventory.GetByRole(AriaRole.Button, new() { Name = "deployment-credential", Exact = true });
        var ssh = inventory.GetByRole(AriaRole.Button, new() { Name = "ssh-signing-authority", Exact = true });
        var selection = page.Locator(".domain-detail-panel .panel-title");
        await Expect(selection).ToHaveTextAsync("deployment-credential");
        await Expect(deployment).ToHaveAttributeAsync("aria-current", "true");
        var management = page.GetByRole(AriaRole.Region, new() { Name = Text("憑證管理資訊", "Credential management information"), Exact = true });
        await Expect(management).ToBeVisibleAsync();

        var expiry = management.Locator(".definition-grid");
        var leases = management.GetByRole(AriaRole.Region, new() { Name = Text("安全租約狀態", "Safe lease status"), Exact = true });
        var history = management.GetByRole(AriaRole.Region, new() { Name = Text("遮罩後使用歷史", "Masked usage history"), Exact = true });
        await Expect(expiry).ToHaveCountAsync(0);
        await Expect(leases).ToHaveCountAsync(0);
        await Expect(history).ToHaveCountAsync(0);

        var expiryTab = management.GetByRole(AriaRole.Button, new() { Name = Text("版本期限", "Version expiry"), Exact = true });
        await expiryTab.FocusAsync();
        await expiryTab.PressAsync("Enter");
        var expiryFields = expiry.Locator("dd");
        await Expect(expiryFields.Nth(0)).ToHaveTextAsync("12");
        await Expect(expiryFields.Nth(1)).ToHaveTextAsync("4");
        await Expect(expiryFields.Nth(2)).ToHaveTextAsync(Text("有效", "Active"));
        await VerifyTimeAsync(expiryFields.Nth(3).Locator("time"));

        await management.GetByRole(AriaRole.Button, new() { Name = Text("租約狀態", "Lease status"), Exact = true }).ClickAsync();
        var leaseRows = leases.Locator("tbody tr");
        var previous = management.GetByRole(AriaRole.Button, new() { Name = Text("上一頁", "Previous page"), Exact = true });
        var next = management.GetByRole(AriaRole.Button, new() { Name = Text("下一頁", "Next page"), Exact = true });
        await Expect(leases.GetByRole(AriaRole.Columnheader))
            .ToHaveTextAsync(english ? ["Kind", "State", "Expires", "Expired", "Used", "Remaining", "Active"]
                : ["類型", "狀態", "到期時間", "已到期", "已使用", "剩餘次數", "使用中"]);
        await Expect(leaseRows).ToHaveCountAsync(25);
        await Expect(leaseRows.First.GetByRole(AriaRole.Cell).Nth(0)).ToHaveTextAsync(Text("使用", "Use"));
        await Expect(leaseRows.First.GetByRole(AriaRole.Cell).Nth(1)).ToHaveTextAsync(Text("有效", "Active"));
        await VerifyTimeAsync(leaseRows.First.Locator("time"));
        await Expect(leaseRows.First.GetByRole(AriaRole.Cell).Nth(4)).ToHaveTextAsync("1");
        await Expect(leaseRows.First.GetByRole(AriaRole.Cell).Nth(5)).ToHaveTextAsync("2");
        await Expect(previous).ToBeDisabledAsync();
        await next.ClickAsync();
        await Expect(leaseRows).ToHaveCountAsync(1);
        await Expect(leaseRows.First.GetByRole(AriaRole.Cell).Nth(1)).ToHaveTextAsync(Text("已撤銷", "Revoked"));
        await Expect(next).ToBeDisabledAsync();
        await previous.ClickAsync();
        await Expect(leaseRows).ToHaveCountAsync(25);

        var historyTab = management.GetByRole(AriaRole.Button, new() { Name = Text("使用歷史", "Usage history"), Exact = true });
        await historyTab.PressAsync("Enter");
        var error = management.GetByRole(AriaRole.Alert);
        await Expect(error).ToContainTextAsync(Text("管理資訊不可用", "Management information unavailable"));
        await Expect(error).Not.ToContainTextAsync("Synthetic history service unavailable");
        await Expect(leases).ToHaveCountAsync(0);
        await Expect(history).ToHaveCountAsync(0);
        await Expect(next).ToHaveCountAsync(0);
        await CaptureAsync("history-failure");

        await historyTab.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        var historyRows = history.Locator("tbody tr");
        await Expect(history.GetByRole(AriaRole.Columnheader)).ToHaveTextAsync(new[] { Text("操作", "Operation"), Text("時間", "Time") });
        await Expect(historyRows).ToHaveCountAsync(25);
        await Expect(historyRows.First.GetByRole(AriaRole.Cell).First).ToHaveTextAsync(Text("使用", "Use"));
        await VerifyTimeAsync(historyRows.First.Locator("time"));
        await next.ClickAsync();
        await Expect(historyRows).ToHaveCountAsync(1);
        await Expect(historyRows.First.GetByRole(AriaRole.Cell).First).ToHaveTextAsync(Text("新增版本", "Add version"));
        await VerifyTimeAsync(historyRows.First.Locator("time"));
        await Expect(next).ToBeDisabledAsync();
        await CaptureAsync("history-readback");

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
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = Text("開始揭露", "Start reveal"), Exact = true })).ToBeDisabledAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = Text("撤銷憑證", "Revoke credential"), Exact = true })).ToBeDisabledAsync();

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

        async Task VerifyTimeAsync(ILocator timestamp)
        {
            await Expect(timestamp).ToHaveTextAsync(new Regex(@"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}$"));
            await Expect(timestamp).ToHaveAttributeAsync("datetime", new Regex(@"^\d{4}-\d{2}-\d{2}T"));
        }

        async Task CaptureAsync(string scene)
        {
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new()
            {
                Path = Path.Combine(_fixture.ArtifactDirectory, $"secret-management-{scene}-{width}-{Text("zh-Hant", "en")}.png")
            });
        }
    }
}
