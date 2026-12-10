using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Fact]
    public async Task Personal_totp_enrollment_hides_setup_and_recovery_codes_after_use()
    {
        const string authenticationPath = "/account/authentication";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("personal-totp", 320, 844));
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, authenticationPath);
        var fixtureUri = new Uri(_fixture.BaseUri, $"{authenticationPath}?totpFixture=true");
        await page.GotoAsync(fixtureUri.ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

        var start = page.GetByRole(AriaRole.Button, new() { Name = "開始設定驗證器", Exact = true });
        var seed = page.GetByText("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567", new() { Exact = true });
        var firstRecoveryCode = page.GetByText("11111111111111111111", new() { Exact = true });
        var secondRecoveryCode = page.GetByText("22222222222222222222", new() { Exact = true });
        await Expect(start).ToBeVisibleAsync();
        await Expect(seed).ToHaveCountAsync(0);
        await Expect(firstRecoveryCode).ToHaveCountAsync(0);

        await start.ClickAsync();
        var password = page.GetByLabel("目前帳號密碼", new() { Exact = true });
        await Expect(password).ToHaveAttributeAsync("type", "password");
        await password.FillAsync("synthetic-fixture-password");
        await page.GetByRole(AriaRole.Button, new() { Name = "驗證密碼並取得設定金鑰", Exact = true }).ClickAsync();

        await Expect(seed).ToBeVisibleAsync();
        Assert.True(await page.Locator("main").EvaluateAsync<bool>("element => element.scrollWidth <= element.clientWidth + 2"));
        await Expect(password).ToHaveCountAsync(0);
        await Expect(firstRecoveryCode).ToHaveCountAsync(0);
        var code = page.GetByLabel("6 位數驗證碼", new() { Exact = true });
        await code.FillAsync("012345");
        await Expect(code).ToHaveValueAsync("012345");
        await page.GetByRole(AriaRole.Button, new() { Name = "啟用驗證器", Exact = true }).ClickAsync();

        await Expect(firstRecoveryCode).ToBeVisibleAsync();
        await Expect(secondRecoveryCode).ToBeVisibleAsync();
        await Expect(seed).ToHaveCountAsync(0);
        await Expect(code).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { Name = "我已保存復原碼", Exact = true }).ClickAsync();

        await Expect(firstRecoveryCode).ToHaveCountAsync(0);
        await Expect(secondRecoveryCode).ToHaveCountAsync(0);
        await Expect(start).ToHaveCountAsync(0);
        await Expect(page.GetByText("已啟用", new() { Exact = true })).ToBeVisibleAsync();
    }
}
