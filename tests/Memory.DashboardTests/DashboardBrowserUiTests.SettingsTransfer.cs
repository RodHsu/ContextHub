using System.Text.Json;
using Memory.Dashboard.Services;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Fact]
    public async Task Settings_Import_Should_Require_A_New_Preview_After_Options_Change()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("settings-import", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/settings?uiProfile=dense");

        await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await Expect(page.Locator(".page-viewport")).ToHaveAttributeAsync("lang", "en");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/settings?uiProfile=dense").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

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
        var bundle = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            @namespace = "settings-import-test",
            exportedAtUtc = DateTimeOffset.UnixEpoch,
            sections = new[] { InstanceTransferSection.SystemSettings },
            systemSettings = new { behavior = new { }, dashboardAuth = new { adminUsername = "browser-fixture-admin", sessionTimeoutMinutes = 60 } }
        });
        await page.GetByLabel("Select an import package").SetInputFilesAsync(new FilePayload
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
        var preview = page.GetByRole(AriaRole.Button, new() { Name = "Preview import", Exact = true });
        var confirm = page.GetByRole(AriaRole.Button, new() { Name = "Confirm import", Exact = true });
        var panel = page.Locator(".settings-transfer-preview");
        await preview.ClickAsync();
        await Expect(panel).ToBeVisibleAsync();
        await Expect(confirm).ToBeEnabledAsync();

        var passphrase = page.GetByLabel("Import passphrase", new() { Exact = true });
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
