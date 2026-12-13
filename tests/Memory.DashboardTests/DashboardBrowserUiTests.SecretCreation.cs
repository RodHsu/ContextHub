using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false, false)]
    [InlineData(375, 812, false, true)]
    [InlineData(1440, 900, true, false)]
    [InlineData(1440, 900, true, true)]
    public async Task Secrets_metadata_creation_requires_review_and_refreshes_inventory_without_retrying(
        int width, int height, bool english, bool uncertainResult)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("secret-create", width, height));
        var page = await context.NewPageAsync();
        const string route = "/secrets?secretCreateFixture=true";
        await LoginAndOpenAsync(page, route);
        if (english)
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", "en");
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
        }
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();

        var panel = page.GetByRole(AriaRole.Region, new()
        {
            Name = Text("建立憑證中繼資料", "Create Secret metadata"),
            Exact = true
        });
        var inventory = page.Locator(".domain-list-panel");
        var start = Button("新增憑證", "Add Secret");
        var password = panel.GetByLabel(Text("目前帳號密碼", "Current account password"), new() { Exact = true });
        var submit = Button("驗證並建立", "Verify and create");
        var cancel = Button("取消", "Cancel");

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
            await Expect(panel.GetByText(Text("無法確認是否已建立", "Could not confirm creation"))).ToBeVisibleAsync();
            await Expect(submit).ToHaveCountAsync(0);
            await Expect(password).ToHaveCountAsync(0);
            await Expect(inventory.GetByText(destinationName, new() { Exact = true })).ToHaveCountAsync(0);
            await Button("重新讀取清冊", "Reload inventory").ClickAsync();
        }

        var row = inventory.GetByRole(AriaRole.Row).Filter(new() { HasText = destinationName });
        await Expect(row).ToHaveCountAsync(1);
        await Expect(row.GetByRole(AriaRole.Cell).Nth(1)).ToHaveTextAsync(Text("API 權杖", "API token"));
        await Expect(row.GetByRole(AriaRole.Cell).Nth(3)).ToHaveTextAsync("-");
        var when = row.Locator("time");
        await Expect(when).ToHaveTextAsync(new Regex(@"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}$"));
        await Expect(when).ToHaveAttributeAsync("datetime", new Regex(@"^\d{4}-\d{2}-\d{2}T"));
        var notice = panel.GetByRole(AriaRole.Status);
        await Expect(notice).ToContainTextAsync(uncertainResult
            ? Text("清冊已出現同名憑證", "The inventory contains a Secret with this name")
            : Text("憑證已建立", "Secret created"));
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
        await panel.ScreenshotAsync(new()
        {
            Path = Path.Combine(_fixture.ArtifactDirectory,
                $"secret-create-{width}-{Text("zh-Hant", "en")}-{(uncertainResult ? "readback" : "confirmed")}.png")
        });
        await Expect(password).ToHaveCountAsync(0);
        await Expect(inventory.GetByText(cancelledName, new() { Exact = true })).ToHaveCountAsync(0);

        ILocator Button(string zh, string en)
            => panel.GetByRole(AriaRole.Button, new() { Name = Text(zh, en), Exact = true });

        string Text(string zh, string en) => english ? en : zh;

        async Task ReviewAsync(string name)
        {
            await start.ClickAsync();
            await Expect(password).ToHaveCountAsync(0);
            await panel.GetByLabel(Text("名稱", "Name"), new() { Exact = true }).FillAsync(name);
            var kind = panel.GetByLabel(Text("類型", "Kind"), new() { Exact = true });
            await kind.SelectOptionAsync("ApiToken");
            var option = kind.Locator("option:checked");
            await Expect(option).ToHaveTextAsync(Text("API 權杖", "API token"));
            await Button("確認建立資料", "Review metadata").PressAsync("Enter");
            await Expect(page.GetByText(name, new() { Exact = true })).ToBeVisibleAsync();
            var fields = panel.Locator(".definition-grid dd");
            await Expect(fields).ToHaveTextAsync(["default", name, Text("API 權杖", "API token")]);
            await Expect(fields.Last).Not.ToHaveTextAsync("ApiToken");
            await Expect(password).ToHaveAttributeAsync("type", "password");
        }
    }
}
