using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false, "Pacific/Kiritimati")]
    [InlineData(1440, 900, true, "Pacific/Honolulu")]
    public async Task Personal_totp_and_recovery_deadlines_are_visible_without_activating_or_replacing_codes(
        int width, int height, bool english, string zone)
    {
        const string authPath = "/account/authentication";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("personal-mfa-deadlines", width, height), zone);
        var page = await context.NewPageAsync();
        var baseUri = new UriBuilder(_fixture.BaseUri) { Host = "localhost" }.Uri;
        await page.GotoAsync(new Uri(baseUri, $"/login?returnUrl={Uri.EscapeDataString(authPath)}").ToString());
        await page.Locator("input[name='Username']").FillAsync("admin");
        await page.Locator("input[name='Password']").FillAsync("ContextHub!123");
        await Task.WhenAll(
            page.WaitForURLAsync(url => new Uri(url).AbsolutePath == authPath),
            page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync());
        if (english)
        {
            await page.GotoAsync(new Uri(baseUri, "/preferences").ToString());
            await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", "en");
        }

        // Independent, short-lived UTC seeds respect the product's real expiry window.
        var now = DateTimeOffset.UtcNow;
        var totpExpiry = now.AddMinutes(20);
        var recoveryExpiry = now.AddMinutes(25);
        await OpenProbeAsync("totpFixture=true&personalMfaDateProbe=totp", totpExpiry);
        var status = page.GetByText(Text("驗證器應用程式（TOTP）", "Authenticator app (TOTP)"), new() { Exact = true }).Locator("../dd");
        await Expect(status).ToHaveTextAsync(Text("未啟用", "Not enabled"));
        var totp = page.Locator("section[aria-labelledby='personal-totp-heading']");
        await totp.GetByRole(AriaRole.Button, new() { Name = Text("開始設定驗證器", "Set up authenticator"), Exact = true }).PressAsync("Enter");
        await totp.GetByLabel(Text("目前帳號密碼", "Current account password"), new() { Exact = true }).FillAsync("synthetic-fixture-password");
        await totp.GetByRole(AriaRole.Button, new()
        {
            Name = Text("驗證密碼並取得設定金鑰", "Verify password and get setup key"),
            Exact = true
        }).PressAsync("Enter");
        var setup = totp.Locator("p").Filter(new() { HasText = Text("設定期限", "Setup expires") });
        await Expect(setup).ToBeVisibleAsync();
        await AssertFixtureTimeAsync(setup.Locator("time"), totpExpiry, zone);
        await Expect(totp.GetByLabel(Text("6 位數驗證碼", "6-digit verification code"), new() { Exact = true })).ToHaveValueAsync(string.Empty);
        await totp.GetByRole(AriaRole.Button, new() { Name = Text("取消設定", "Cancel setup"), Exact = true }).PressAsync("Enter");
        await Expect(setup).ToHaveCountAsync(0);
        await Expect(status).ToHaveTextAsync(Text("未啟用", "Not enabled"));

        await OpenProbeAsync("webAuthnFixture=totp&personalMfaDateProbe=recovery", recoveryExpiry);
        await Expect(status).ToHaveTextAsync(Text("已啟用", "Enabled"));
        var recovery = page.Locator("section[aria-labelledby='recovery-rotation-heading']");
        await recovery.GetByRole(AriaRole.Button, new() { Name = Text("更換復原碼", "Replace recovery codes"), Exact = true }).PressAsync("Enter");
        var expires = recovery.Locator("p").Filter(new() { HasText = Text("這次驗證有效至", "This verification expires") });
        await Expect(expires).ToBeVisibleAsync();
        await AssertFixtureTimeAsync(expires.Locator("time"), recoveryExpiry, zone);
        await recovery.GetByRole(AriaRole.Button, new() { Name = Text("取消", "Cancel"), Exact = true }).PressAsync("Enter");
        await Expect(expires).ToHaveCountAsync(0);
        await Expect(recovery.GetByRole(AriaRole.Heading, new() { Name = Text("新的 TOTP 復原碼", "New TOTP recovery codes"), Exact = true }))
            .ToHaveCountAsync(0);
        await Expect(status).ToHaveTextAsync(Text("已啟用", "Enabled"));

        string Text(string zh, string en) => english ? en : zh;

        async Task OpenProbeAsync(string flags, DateTimeOffset expiry)
        {
            var seed = Uri.EscapeDataString(expiry.ToString("O", CultureInfo.InvariantCulture));
            await page.GotoAsync(new Uri(baseUri, $"{authPath}?{flags}&mfaExpiresAt={seed}").ToString());
            await page.ReloadAsync();
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
            await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        }
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Failed_maintenance_and_job_options_are_localized_without_changing_machine_values(
        int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("maintenance-failure-and-jobs-labels", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/jobs?inventoryLoad=true&jobsMaintenanceFailedPhase=true", english);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

        var phase = page.Locator(".jobs-maintenance-card")
            .GetByText(Text("階段", "Phase"), new() { Exact = true }).Locator("../dd");
        await Expect(phase).ToHaveTextAsync(Text("失敗", "Failed"));
        var status = page.GetByRole(AriaRole.Combobox, new() { Name = Text("工作狀態", "Job status"), Exact = true });
        await Expect(status.Locator("option")).ToHaveTextAsync(english
            ? ["All statuses", "Pending", "Running", "Completed", "Failed"]
            : ["全部狀態", "等待中", "執行中", "已完成", "失敗"]);
        foreach (var value in new[] { "Pending", "Running", "Completed", "Failed" })
            await Expect(status.Locator($"option[value='{value}']")).ToHaveCountAsync(1);

        var kind = page.GetByRole(AriaRole.Combobox, new() { Name = Text("工作類型", "Job type"), Exact = true });
        await Expect(kind.Locator("option[value='IngestConversation']"))
            .ToHaveTextAsync(Text("整理對話檢查點", "Ingest conversation checkpoint"));
        await Expect(kind.Locator("option[value='PromoteConversationInsights']"))
            .ToHaveTextAsync(Text("提升對話洞察", "Promote conversation insights"));

        string Text(string zh, string en) => english ? en : zh;
    }
}
