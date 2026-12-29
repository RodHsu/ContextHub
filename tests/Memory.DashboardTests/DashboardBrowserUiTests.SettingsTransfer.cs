using System.Text.Json;
using Memory.Application;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settings_query_default_has_a_localized_accessible_name_and_reads_back_the_saved_value(bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("settings-query-locale", 320, 700));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/settings?uiProfile=dense&settingsReadback=true", english);
        var query = page.Locator(".settings-query-grid");
        var checkbox = query.GetByRole(AriaRole.Checkbox, new()
        {
            Name = english ? "Read shared summaries by default" : "預設讀取共用綜合層",
            Exact = true
        });
        var project = query.GetByLabel(english ? "Default project ID" : "預設專案 ID", new() { Exact = true });
        var originalProjectId = await project.InputValueAsync();
        var originalValue = await checkbox.IsCheckedAsync();
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Save settings" : "儲存設定", Exact = true });
        var reload = page.GetByRole(AriaRole.Button, new() { Name = english ? "Reload" : "重新讀取", Exact = true });
        var status = page.Locator(".settings-feedback[role=status]");
        var checkboxBounds = await checkbox.BoundingBoxAsync();
        Assert.NotNull(checkboxBounds);
        Assert.True(checkboxBounds.Width >= 12);

        await checkbox.FocusAsync();
        await Expect(checkbox).ToBeFocusedAsync();
        await checkbox.PressAsync("Space");
        await save.PressAsync("Enter");
        await Expect(status).ToContainTextAsync(english ? "Settings saved." : "設定已儲存。");
        Assert.Equal("static", await status.Locator(".toast").EvaluateAsync<string>("notice => getComputedStyle(notice).position"));
        await checkbox.PressAsync("Space");
        await Expect(checkbox).ToBeCheckedAsync(new() { Checked = originalValue });
        await reload.PressAsync("Enter");
        await Expect(checkbox).ToBeCheckedAsync(new() { Checked = !originalValue });
        await Expect(project).ToHaveValueAsync(originalProjectId);

        await checkbox.PressAsync("Space");
        await save.PressAsync("Enter");
        await Expect(status).ToContainTextAsync(english ? "Settings saved." : "設定已儲存。");
        await Expect(checkbox).ToBeCheckedAsync(new() { Checked = originalValue });
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Settings_service_failure_preserves_values_and_can_be_reloaded(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("settings-service-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/settings?uiProfile=dense&settingsRecovery=true", english);
        var timeout = page.GetByLabel(english ? "Session Timeout (minutes)" : "工作階段時限（分鐘）", new() { Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Save settings" : "儲存設定", Exact = true });
        var reload = page.GetByRole(AriaRole.Button, new() { Name = english ? "Reload" : "重新讀取", Exact = true });
        var error = page.Locator(".settings-operation-error");
        var saveFailure = english ? "Could not save settings. Reload to verify the current values." : "無法儲存設定，請重新讀取以確認目前的值。";
        var readFailure = english ? "Could not reload settings. Try reloading again." : "無法重新讀取設定，請再試一次。";
        await Expect(timeout).ToHaveValueAsync("480");
        await timeout.FillAsync("61");
        await save.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(saveFailure);
        await Expect(timeout).ToHaveValueAsync("61");
        await Expect(page.GetByText("SETTINGS_FIXTURE_UNAVAILABLE", new() { Exact = false })).ToHaveCountAsync(0);

        await reload.PressAsync("Enter");
        await Expect(timeout).ToHaveValueAsync("480");
        await timeout.FillAsync("60");
        await save.PressAsync("Enter");
        await Expect(page.Locator(".toast")).ToContainTextAsync(english ? "Settings saved." : "設定已儲存。");
        await reload.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(readFailure);
        await Expect(timeout).ToHaveValueAsync("60");
        await error.ScrollIntoViewIfNeededAsync();
        await AssertSettingsAlertFitsAsync(error);
        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        await page.ScreenshotAsync(new()
        {
            Path = Path.Combine(_fixture.ArtifactDirectory, $"settings-service-recovery-{width}-{(english ? "en" : "zh-Hant")}.png")
        });
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));

        await reload.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        await Expect(timeout).ToHaveValueAsync("60");
        await Expect(page.Locator(".settings-info-panel time").First).ToContainTextAsync("2026/04/13");
    }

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
        var error = page.Locator(".settings-operation-error");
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
        var error = page.Locator(".settings-operation-error");
        await file.SetInputFilesAsync(new FilePayload
        {
            Name = "invalid-settings-package.json",
            MimeType = "application/json",
            Buffer = "{ invalid json"u8.ToArray()
        });
        await Expect(preview).ToBeEnabledAsync();
        await preview.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english ? "The package is not valid JSON." : "匯入套件不是有效的 JSON。");
        await AssertSettingsAlertFitsAsync(error);
        await Expect(panel).ToHaveCountAsync(0);
        await Expect(confirm).ToBeDisabledAsync();

        await file.SetInputFilesAsync(CreateSettingsImportPackage());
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Settings_import_can_be_read_back_after_a_failure(bool english, bool partial)
    {
        await using var context = await _fixture.CreateContextAsync(new("settings-import-readback", 390, 844));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/settings?uiProfile=dense&settingsRecovery=true", english);
        var sections = page.Locator(".transfer-scope-grid input");
        await sections.Nth(0).CheckAsync();
        await sections.Nth(1).UncheckAsync();
        await sections.Nth(2).SetCheckedAsync(partial);
        await page.GetByLabel(english ? "Select an import package" : "選擇匯入套件").SetInputFilesAsync(CreateSettingsImportPackage(partial));
        var preview = page.GetByRole(AriaRole.Button, new() { Name = english ? "Preview import" : "預覽匯入", Exact = true });
        await Expect(preview).ToBeEnabledAsync();
        await preview.PressAsync("Enter");
        if (partial) await Expect(page.Locator(".settings-transfer-preview")).ToContainTextAsync("500");
        var confirm = page.GetByRole(AriaRole.Button, new() { Name = english ? "Confirm import" : "確認匯入", Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Save settings" : "儲存設定", Exact = true });
        var reload = page.GetByRole(AriaRole.Button, new() { Name = english ? "Reload" : "重新讀取", Exact = true });
        var timeout = page.GetByLabel(english ? "Session Timeout (minutes)" : "工作階段時限（分鐘）", new() { Exact = true });
        var message = partial
            ? english ? "The import outcome is unconfirmed. Reload settings and review a new preview before retrying." : "無法確認匯入結果。請重新讀取設定，再重新預覽後重試。"
            : english ? "Import completed. Reload to verify the current settings." : "匯入已完成。請重新讀取以確認目前設定。";
        var readback = page.GetByRole(AriaRole.Alert).Filter(new() { HasText = message });
        await Expect(confirm).ToBeEnabledAsync();
        await confirm.PressAsync("Enter");
        await Expect(readback).ToBeVisibleAsync();
        await AssertSettingsAlertFitsAsync(readback);
        await Expect(save).ToBeDisabledAsync();
        await Expect(preview).ToBeDisabledAsync();
        await Expect(confirm).ToBeDisabledAsync();
        await Expect(timeout).ToHaveValueAsync("480");
        await Expect(page.GetByText("FIXTURE_UNAVAILABLE", new() { Exact = false })).ToHaveCountAsync(0);
        await reload.PressAsync("Enter");
        if (partial)
        {
            await Expect(page.Locator(".settings-operation-error")).ToBeVisibleAsync();
            await Expect(readback).ToBeVisibleAsync();
            await Expect(save).ToBeDisabledAsync();
            await reload.PressAsync("Enter");
        }
        await Expect(readback).ToHaveCountAsync(0);
        await Expect(save).ToBeEnabledAsync();
        await Expect(preview).ToBeEnabledAsync();
        await Expect(confirm).ToBeDisabledAsync();
        await Expect(timeout).ToHaveValueAsync("60");
    }

    private static async Task AssertSettingsAlertFitsAsync(ILocator alert)
    {
        var fits = await alert.EvaluateAsync<bool>("""
            element => {
                const range = document.createRange();
                range.selectNodeContents(element);
                const text = range.getBoundingClientRect();
                const frame = element.getBoundingClientRect();
                const next = element.nextElementSibling?.getBoundingClientRect();
                return text.right <= frame.right + 1 && text.bottom <= frame.bottom + 1 &&
                    (!next || frame.bottom <= next.top + 1);
            }
            """);
        Assert.True(fits);
    }

    private static FilePayload CreateSettingsImportPackage(bool includePreferences = false, int preferenceCount = 500)
    {
        var bundle = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            @namespace = "settings-import-test",
            exportedAtUtc = DateTimeOffset.UnixEpoch,
            sections = includePreferences
                ? new[] { InstanceTransferSection.SystemSettings, InstanceTransferSection.UserPreferences }
                : new[] { InstanceTransferSection.SystemSettings },
            systemSettings = new
            {
                behavior = new InstanceBehaviorSettingsUpdateRequest(
                    ConversationAutomationEnabled: false,
                    HostEventIngestionEnabled: true,
                    AgentSupplementalIngestionEnabled: true,
                    IdleThresholdMinutes: 20,
                    PromotionMode: "Automatic",
                    ExcerptMaxLength: 240,
                    DefaultProjectId: "ContextHub",
                    DefaultQueryMode: MemoryQueryMode.CurrentOnly,
                    DefaultUseSummaryLayer: false,
                    SharedSummaryAutoRefreshEnabled: true,
                    SnapshotPolling: new DashboardSnapshotPollingSettingsUpdateRequest(5, 5, 5, 5, 5, 5, 5, 15),
                    OverviewPollingSeconds: 5,
                    MetricsPollingSeconds: 5,
                    JobsPollingSeconds: 5,
                    LogsPollingSeconds: 5,
                    PerformancePollingSeconds: 5),
                dashboardAuth = new { adminUsername = "browser-fixture-admin", sessionTimeoutMinutes = 60 }
            },
            userPreferences = includePreferences ? Enumerable.Range(1, preferenceCount).Select(index => new
            {
                key = $"settings-import-fault-{index:000}",
                kind = default(UserPreferenceKind),
                title = $"Synthetic preference {index:000}",
                content = "合成匯入測試偏好資料 · Synthetic import recovery test data",
                rationale = "Fixture",
                tags = Array.Empty<string>(),
                importance = 0.5m,
                confidence = 0.5m,
                status = MemoryStatus.Active
            }).ToArray() : null
        });
        return new FilePayload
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
        };
    }
}
