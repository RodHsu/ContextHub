using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_webauthn_enrollment_creates_a_browser_credential_and_refreshes_status(bool hasActiveTotp)
    {
        const string authenticationPath = "/account/authentication";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("personal-webauthn", 390, 844));
        var page = await context.NewPageAsync();
        var baseUri = new UriBuilder(_fixture.BaseUri) { Host = "localhost" }.Uri;

        await page.GotoAsync(new Uri(baseUri, $"/login?returnUrl={Uri.EscapeDataString(authenticationPath)}").ToString());
        await page.Locator("input[name='Username']").FillAsync("admin");
        await page.Locator("input[name='Password']").FillAsync("ContextHub!123");
        await Task.WhenAll(
            page.WaitForURLAsync(url => new Uri(url).AbsolutePath == authenticationPath),
            page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync());
        var fixtureMode = hasActiveTotp ? "totp" : "true";
        await page.GotoAsync(new Uri(baseUri, $"{authenticationPath}?webAuthnFixture={fixtureMode}").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

        var totpStatus = page.Locator("dl.definition-grid > div").Filter(new()
        {
            Has = page.GetByText("驗證器應用程式（TOTP）", new() { Exact = true })
        }).Locator("dd");
        var webAuthnStatus = page.Locator("dl.definition-grid > div").Filter(new()
        {
            Has = page.GetByText("通行金鑰或安全金鑰（WebAuthn）", new() { Exact = true })
        }).Locator("dd");
        var expectedTotpStatus = hasActiveTotp ? "已啟用" : "未啟用";
        await Expect(totpStatus).ToHaveTextAsync(expectedTotpStatus);
        await Expect(webAuthnStatus).ToHaveTextAsync("未啟用");

        var session = await context.NewCDPSessionAsync(page);
        try
        {
            await session.SendAsync("WebAuthn.enable");
            var authenticator = await session.SendAsync("WebAuthn.addVirtualAuthenticator", new()
            {
                ["options"] = new
                {
                    protocol = "ctap2",
                    transport = "internal",
                    hasResidentKey = true,
                    hasUserVerification = true,
                    automaticPresenceSimulation = true,
                    isUserVerified = true
                }
            });
            var authenticatorId = authenticator!.Value.GetProperty("authenticatorId").GetString();

            var start = page.GetByRole(AriaRole.Button, new() { Name = "開始設定通行金鑰", Exact = true });
            await start.ClickAsync();
            var password = page.GetByLabel("目前帳號密碼", new() { Exact = true });
            var code = page.GetByLabel("6 位數驗證碼", new() { Exact = true });
            if (hasActiveTotp)
            {
                await Expect(code).ToBeVisibleAsync();
                await Expect(password).ToHaveCountAsync(0);
                await code.FillAsync("012345");
                await Expect(code).ToHaveValueAsync("012345");
                await page.GetByRole(AriaRole.Button, new() { Name = "驗證 TOTP 並取得註冊選項", Exact = true }).ClickAsync();
            }
            else
            {
                await Expect(password).ToHaveAttributeAsync("type", "password");
                await Expect(code).ToHaveCountAsync(0);
                await password.FillAsync("synthetic-fixture-password");
                await page.GetByRole(AriaRole.Button, new() { Name = "驗證密碼並取得註冊選項", Exact = true }).ClickAsync();
            }
            await page.GetByRole(AriaRole.Button, new() { Name = "建立 WebAuthn 憑證", Exact = true }).ClickAsync();

            await Expect(webAuthnStatus).ToHaveTextAsync("已啟用");
            await Expect(totpStatus).ToHaveTextAsync(expectedTotpStatus);
            await Expect(start).ToHaveCountAsync(0);

            var result = await session.SendAsync("WebAuthn.getCredentials", new() { ["authenticatorId"] = authenticatorId! });
            var credentials = result!.Value.GetProperty("credentials");
            Assert.Equal(1, credentials.GetArrayLength());
            Assert.Equal("localhost", credentials[0].GetProperty("rpId").GetString());
            Assert.True(credentials[0].GetProperty("isResidentCredential").GetBoolean());
        }
        finally
        {
            await session.DetachAsync();
        }
    }
}
