using System.Text.Json;
using Memory.Dashboard.Services;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Settings_validation_rejects_invalid_values_and_recovers_in_either_language(int width, int height, bool english)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("settings-validation", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/settings?uiProfile=dense", english);

        var timeout = page.GetByLabel(english ? "Session Timeout (minutes)" : "工作階段時限（分鐘）", new() { Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Save settings" : "儲存設定", Exact = true });
        var error = page.Locator(".toast-error");
        await timeout.FillAsync("29");
        await save.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english
            ? "SessionTimeoutMinutes must be between 30 and 1440."
            : "工作階段時限必須介於 30 至 1440 分鐘。");

        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        await page.ScreenshotAsync(new()
        {
            Path = Path.Combine(_fixture.ArtifactDirectory, $"settings-validation-{width}-{(english ? "en" : "zh-Hant")}.png")
        });
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));

        await timeout.FillAsync("60");
        await save.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        await Expect(page.Locator(".toast")).ToContainTextAsync(english ? "Settings saved." : "設定已儲存。");
        await Expect(timeout).ToHaveValueAsync("60");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settings_Import_Should_Require_A_New_Preview_After_Options_Change(bool english)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("settings-import", 390, 844));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/settings?uiProfile=dense", english);

        var automationControls = page.Locator(".settings-toggle-grid-4 input[type=checkbox]");
        await Expect(automationControls).ToHaveCountAsync(4);
        foreach (var checkbox in await automationControls.AllAsync())
        {
            var bounds = await checkbox.BoundingBoxAsync();
            Assert.NotNull(bounds);
            Assert.True(bounds.Width >= 12);
        }

        var sections = page.Locator(".transfer-scope-grid input");
        await sections.Nth(0).CheckAsync();
        await sections.Nth(1).UncheckAsync();
        await sections.Nth(2).UncheckAsync();
        var file = page.GetByLabel(english ? "Select an import package" : "選擇匯入套件");
        var preview = page.GetByRole(AriaRole.Button, new() { Name = english ? "Preview import" : "預覽匯入", Exact = true });
        var confirm = page.GetByRole(AriaRole.Button, new() { Name = english ? "Confirm import" : "確認匯入", Exact = true });
        var panel = page.Locator(".settings-transfer-preview");
        var error = page.Locator(".toast-error");
        await file.SetInputFilesAsync(new FilePayload
        {
            Name = "invalid-settings-package.json",
            MimeType = "application/json",
            Buffer = "{ invalid json"u8.ToArray()
        });
        await Expect(preview).ToBeEnabledAsync();
        await preview.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english ? "The package is not valid JSON." : "匯入套件不是有效的 JSON。");
        await Expect(panel).ToHaveCountAsync(0);
        await Expect(confirm).ToBeDisabledAsync();

        var bundle = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            @namespace = "settings-import-test",
            exportedAtUtc = DateTimeOffset.UnixEpoch,
            sections = new[] { InstanceTransferSection.SystemSettings },
            systemSettings = new { behavior = new { }, dashboardAuth = new { adminUsername = "browser-fixture-admin", sessionTimeoutMinutes = 60 } }
        });
        await file.SetInputFilesAsync(new FilePayload
        {
            Name = "settings-import-fixture.json",
            MimeType = "application/json",
            Buffer = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1,
                format = "contexthub-instance-transfer",
                encrypted = false,
                algorithm = "none",
                payloadBase64 = Convert.ToBase64String(bundle)
            })
        });
        await Expect(preview).ToBeEnabledAsync();
        await preview.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        await Expect(panel).ToBeVisibleAsync();
        await Expect(confirm).ToBeEnabledAsync();

        var passphrase = page.GetByLabel(english ? "Import passphrase" : "匯入密碼", new() { Exact = true });
        await passphrase.FillAsync("different test passphrase");
        await Expect(panel).ToHaveCountAsync(0);
        await Expect(confirm).ToBeDisabledAsync();

        await passphrase.ClearAsync();
        await preview.ClickAsync();
        await Expect(confirm).ToBeEnabledAsync();
        await sections.Nth(2).CheckAsync();
        await Expect(panel).ToHaveCountAsync(0);
        await Expect(confirm).ToBeDisabledAsync();
    }
}
