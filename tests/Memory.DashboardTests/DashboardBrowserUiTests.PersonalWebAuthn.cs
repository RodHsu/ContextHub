using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_webauthn_enrollment_creates_a_browser_credential_and_refreshes_status(bool hasActiveTotp)
        => await RunPersonalWebAuthnEnrollmentAsync(hasActiveTotp);

    [Fact]
    public async Task Personal_recovery_codes_require_the_registered_browser_credential_and_clear_on_exit()
        => await RunPersonalWebAuthnEnrollmentAsync(true, ValidatePersonalRecoveryCodeRotationAsync);

    private async Task RunPersonalWebAuthnEnrollmentAsync(bool hasActiveTotp, Func<IPage, ICDPSession, string, Task>? afterEnrollment = null)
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
            var authenticatorId = authenticator!.Value.GetProperty("authenticatorId").GetString()!;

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

            var result = await session.SendAsync("WebAuthn.getCredentials", new() { ["authenticatorId"] = authenticatorId });
            var credentials = result!.Value.GetProperty("credentials");
            Assert.Equal(1, credentials.GetArrayLength());
            Assert.Equal("localhost", credentials[0].GetProperty("rpId").GetString());
            Assert.True(credentials[0].GetProperty("isResidentCredential").GetBoolean());
            if (afterEnrollment is not null) await afterEnrollment(page, session, authenticatorId);
        }
        finally
        {
            await session.DetachAsync();
        }
    }

    private static async Task ValidatePersonalRecoveryCodeRotationAsync(IPage page, ICDPSession session, string authenticatorId)
    {
        var start = page.GetByRole(AriaRole.Button, new() { Name = "更換復原碼", Exact = true });
        var verify = page.GetByRole(AriaRole.Button, new() { Name = "使用通行金鑰驗證並更換", Exact = true });
        var cancel = page.GetByRole(AriaRole.Button, new() { Name = "取消", Exact = true });
        var dismiss = page.GetByRole(AriaRole.Button, new() { Name = "完成並隱藏復原碼", Exact = true });
        var heading = page.GetByRole(AriaRole.Heading, new() { Name = "新的 TOTP 復原碼", Exact = true });
        var firstCode = page.GetByText("33333333333333333333", new() { Exact = true });
        var secondCode = page.GetByText("44444444444444444444", new() { Exact = true });

        await session.SendAsync("WebAuthn.setAutomaticPresenceSimulation", new() { ["authenticatorId"] = authenticatorId, ["enabled"] = false });
        try
        {
            await start.ClickAsync();
            await Expect(verify).ToBeEnabledAsync();
            await Expect(page.GetByLabel("目前帳號密碼", new() { Exact = true })).ToHaveCountAsync(0);
            await Expect(page.GetByLabel("6 位數驗證碼", new() { Exact = true })).ToHaveCountAsync(0);
            await verify.ClickAsync();
            await Expect(verify).ToBeDisabledAsync();
            await Expect(heading).ToHaveCountAsync(0);
            await cancel.ClickAsync();
            await Expect(verify).ToHaveCountAsync(0);
            await Expect(firstCode).ToHaveCountAsync(0);
        }
        finally
        {
            await session.SendAsync("WebAuthn.setAutomaticPresenceSimulation", new() { ["authenticatorId"] = authenticatorId, ["enabled"] = true });
        }

        await RotateAsync();
        await dismiss.ClickAsync();
        await Expect(firstCode).ToHaveCountAsync(0);
        await Expect(secondCode).ToHaveCountAsync(0);

        await RotateAsync();
        await page.GotoAsync(new Uri(new Uri(page.Url), "/account/tokens").ToString());
        await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/account/tokens");
        await Expect(firstCode).ToHaveCountAsync(0);
        await Expect(secondCode).ToHaveCountAsync(0);

        async Task RotateAsync()
        {
            await start.ClickAsync();
            await verify.ClickAsync();
            await Expect(heading).ToBeVisibleAsync();
            await Expect(firstCode).ToBeVisibleAsync();
            await Expect(secondCode).ToBeVisibleAsync();
        }
    }
}
