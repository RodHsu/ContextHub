using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false, "Pacific/Kiritimati")]
    [InlineData(1440, 900, true, "Pacific/Honolulu")]
    public async Task Personal_registration_options_show_the_fixture_expiry_without_creating_a_credential(
        int width, int height, bool english, string zone)
    {
        const string authPath = "/account/authentication";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("personal-enrollment-expiry", width, height), zone);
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

        // The existing product validates a short-lived options window. Give the fixture an independently
        // authored UTC instant within that real window, rather than replacing the product clock.
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(20);
        var seed = Uri.EscapeDataString(expiresAt.ToString("O", CultureInfo.InvariantCulture));
        await page.GotoAsync(new Uri(baseUri, $"{authPath}?webAuthnFixture=true&personalWebAuthnNamedDates=true&registrationExpiresAt={seed}").ToString());
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

        var status = page.GetByText(Text("通行金鑰或安全金鑰（WebAuthn）", "Passkey or security key (WebAuthn)"), new() { Exact = true })
            .Locator("../dd");
        await Expect(status).ToHaveTextAsync(Text("未啟用", "Not enabled"));
        var panel = page.Locator("section[aria-labelledby='personal-webauthn-heading']");
        await panel.GetByRole(AriaRole.Button, new() { Name = Text("開始設定通行金鑰", "Set up a passkey"), Exact = true }).PressAsync("Enter");
        await panel.GetByLabel(Text("目前帳號密碼", "Current account password"), new() { Exact = true }).FillAsync("synthetic-fixture-password");
        await panel.GetByRole(AriaRole.Button, new()
        {
            Name = Text("驗證密碼並取得註冊選項", "Verify password and get registration options"),
            Exact = true
        }).PressAsync("Enter");

        var expires = panel.Locator("p").Filter(new()
        {
            HasText = Text("在裝置上依提示驗證身分。註冊期限", "Follow the prompts on your device. Registration expires")
        });
        await Expect(expires).ToBeVisibleAsync();
        await AssertFixtureTimeAsync(expires.Locator("time"), expiresAt, zone);
        await panel.GetByRole(AriaRole.Button, new() { Name = Text("取消設定", "Cancel setup"), Exact = true }).PressAsync("Enter");
        await Expect(expires).ToHaveCountAsync(0);
        await Expect(status).ToHaveTextAsync(Text("未啟用", "Not enabled"));

        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(375, 812, false, "Asia/Taipei")]
    [InlineData(1440, 900, true, "America/Los_Angeles")]
    public async Task Settings_status_and_existing_conflict_show_distinct_timestamps_before_any_import(
        int width, int height, bool english, string zone)
    {
        var currentSettingsUtc = new DateTimeOffset(2026, 12, 1, 0, 5, 21, TimeSpan.Zero);
        var existingPreferenceUtc = new DateTimeOffset(2026, 11, 30, 23, 53, 42, TimeSpan.Zero);
        await using var context = await _fixture.CreateContextAsync(new("settings-nonempty-dates", width, height), zone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/settings?uiProfile=dense&settingsNamedDates=true", english);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

        var settingsUpdated = page.Locator(".settings-info-panel")
            .GetByText(Text("最後設定更新", "Settings last updated"), new() { Exact = true }).Locator("../dd/time");
        await AssertFixtureTimeAsync(settingsUpdated, currentSettingsUtc, zone);
        var timeout = page.GetByLabel(Text("工作階段時限（分鐘）", "Session Timeout (minutes)"), new() { Exact = true });
        await Expect(timeout).ToHaveValueAsync("480");
        var sections = page.Locator(".transfer-scope-grid input");
        await sections.Nth(0).CheckAsync();
        await sections.Nth(1).UncheckAsync();
        await sections.Nth(2).CheckAsync();
        await page.GetByLabel(Text("選擇匯入套件", "Select an import package"))
            .SetInputFilesAsync(CreateSettingsImportPackage(includePreferences: true, preferenceCount: 1));
        var previewButton = page.GetByRole(AriaRole.Button, new() { Name = Text("預覽匯入", "Preview import"), Exact = true });
        await Expect(previewButton).ToBeEnabledAsync();
        await previewButton.PressAsync("Enter");

        var preview = page.Locator(".settings-transfer-preview");
        await Expect(preview).ToBeVisibleAsync();
        await Expect(preview).ToContainTextAsync("settings-import-fault-001");
        var existing = preview.Locator("article").Filter(new() { HasText = "settings-import-fault-001" });
        await Expect(existing).ToHaveCountAsync(1);
        await Expect(existing).ToContainTextAsync("SYNTHETIC-EXISTING-PREFERENCE");
        var conflictDate = existing.Locator(".stack-item-meta").Filter(new()
        {
            HasText = Text("既有更新時間", "Last updated")
        }).Locator("time");
        await AssertFixtureTimeAsync(conflictDate, existingPreferenceUtc, zone);
        await AssertFixtureTimeAsync(settingsUpdated, currentSettingsUtc, zone);
        await Expect(timeout).ToHaveValueAsync("480");

        // The first conflict labels the settings replacement; the independently dated second conflict is a preference.
        var configuration = preview.Locator("article").Filter(new() { HasText = "instance-settings" });
        await Expect(configuration).ToContainTextAsync(Text("目前執行個體設定", "Current instance settings"));
        await Expect(configuration).ToContainTextAsync(Text("匯入的執行個體設定", "Incoming instance settings"));
        await Expect(configuration.Locator("time")).ToHaveCountAsync(0);
        await Expect(configuration.GetByText(Text(
            "套用匯入會將管理介面帳號改為 'browser-fixture-admin'，並覆寫工作階段時限與行為設定。",
            "Applying the import changes the Dashboard username to 'browser-fixture-admin' and overwrites session and behavior settings."),
            new() { Exact = false })).ToBeVisibleAsync();
        await Expect(configuration).ToContainTextAsync(Text("套用後會取代目前的可匯出設定值", "Import replaces the current values of the exportable settings."));
        await Expect(timeout).ToHaveValueAsync("480");
        await Expect(existing).ToContainTextAsync(Text("使用者偏好以鍵值識別；套用匯入後，會覆蓋鍵值相同的既有偏好。",
            "An existing preference has the same key. If applied, the import replaces that preference."));

        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(375, 812, false, "Asia/Taipei")]
    [InlineData(1440, 900, true, "America/Los_Angeles")]
    public async Task Jobs_detail_and_existing_maintenance_estimate_show_their_own_timestamps_without_enqueuing(
        int width, int height, bool english, string zone)
    {
        var estimated = new DateTimeOffset(2026, 12, 1, 0, 10, 45, TimeSpan.Zero);
        var started = new DateTimeOffset(2026, 11, 30, 23, 58, 12, TimeSpan.Zero);
        var completed = new DateTimeOffset(2026, 12, 1, 0, 2, 46, TimeSpan.Zero);
        const string jobId = "78710000-0000-0000-0000-000000000002";
        await using var context = await _fixture.CreateContextAsync(new("jobs-named-dates", width, height), zone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/jobs?inventoryLoad=true&jobsNamedDates=true", english);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

        var estimate = page.Locator(".jobs-maintenance-card")
            .GetByText(Text("預估結束", "Estimated end"), new() { Exact = true }).Locator("../dd/time");
        await AssertFixtureTimeAsync(estimate, estimated, zone);
        var detail = page.GetByRole(AriaRole.Region, new() { Name = Text("工作細節", "Job details"), Exact = true });
        var startField = detail.GetByText(Text("開始時間", "Started"), new() { Exact = true }).Locator("../dd");
        var finishField = detail.GetByText(Text("完成時間", "Completed"), new() { Exact = true }).Locator("../dd");
        var region = page.GetByRole(AriaRole.Region, new() { Name = Text("背景工作清單", "Background job list"), Exact = true });
        await region.GetByRole(AriaRole.Button, new()
        {
            NameRegex = new("78710000-0000-0000-0000-000000000001$")
        }).PressAsync("Enter");
        await Expect(startField).ToHaveTextAsync("-");
        await Expect(finishField).ToHaveTextAsync("-");
        await region.GetByRole(AriaRole.Button, new() { NameRegex = new($"{jobId}$") }).PressAsync("Enter");
        await Expect(detail.Locator(".job-detail-id")).ToHaveTextAsync(jobId);
        await AssertFixtureTimeAsync(startField.Locator("time"), started, zone);
        await AssertFixtureTimeAsync(finishField.Locator("time"), completed, zone);
        await AssertFixtureTimeAsync(estimate, estimated, zone);

        string Text(string zh, string en) => english ? en : zh;
    }
}
