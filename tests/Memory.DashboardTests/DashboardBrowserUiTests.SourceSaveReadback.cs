using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Source_save_waits_for_a_fresh_authoritative_catalog_before_confirming(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("source-save-readback", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/sources?sourceSaveReadback=recover", english);
        var rows = page.Locator(".sources-list-scroll article");
        var panel = page.Locator("#source-config-panel");
        var save = panel.GetByRole(AriaRole.Button, new() { Name = Text("儲存來源", "Save source"), Exact = true });
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = Text("重新整理", "Refresh"), Exact = true });
        var pending = page.GetByRole(AriaRole.Status).Filter(new() { HasText = Text("尚未從來源清單確認", "The catalog has not confirmed") });
        var confirmed = page.GetByText(Text("來源設定已儲存，並已從清單讀回確認。", "Source configuration saved and confirmed in the catalog."), new() { Exact = true });
        var sync = rows.GetByRole(AriaRole.Button, new() { Name = Text("立即同步", "Sync now"), Exact = true });
        var stale = page.Locator(".sources-page-stack > [role=alert]");
        var original = rows.GetByRole(AriaRole.Button, new() { Name = "SYNTHETIC-CONFIG-ORIGINAL", Exact = true });
        var detail = page.Locator(".sources-split-layout .detail-panel");
        var config = detail.Locator(".code-block").First;
        var updated = detail.Locator(".definition-grid > div").Filter(new()
        {
            Has = page.GetByText(Text("最近更新", "Last updated"), new() { Exact = true })
        }).Locator("time");

        // This is a configuration-only edit: the row's name does not distinguish stale and current data.
        await rows.GetByRole(AriaRole.Button, new() { Name = Text("編輯", "Edit"), Exact = true }).PressAsync("Enter");
        await Expect(panel.Locator("input").First).ToHaveValueAsync("SYNTHETIC-CONFIG-ORIGINAL");
        await panel.Locator("textarea").First.FillAsync("""{"rootPath":"/isolated-dashboard-fixtures/replaced","order":["first","second"],"rootPath":"/isolated-dashboard-fixtures/source-contract"}""");
        await save.PressAsync("Enter");
        await Expect(stale).ToContainTextAsync("503");
        await Expect(pending).ToBeVisibleAsync();
        await Expect(original).ToBeVisibleAsync();
        await Expect(config).Not.ToContainTextAsync("/isolated-dashboard-fixtures/replaced");
        await Expect(confirmed).ToHaveCountAsync(0);
        await Expect(save).ToBeDisabledAsync();
        await Expect(sync).ToBeDisabledAsync();
        await Expect(page.Locator("main")).Not.ToContainTextAsync("SYNTHETIC-WRITE-READBACK-DIAGNOSTIC");
        await CaptureAsync("pending-503");

        await refresh.PressAsync("Enter");
        await Expect(stale).ToHaveCountAsync(0);
        await Expect(original).ToBeVisibleAsync();
        await Expect(config).ToContainTextAsync("/isolated-dashboard-fixtures/replaced");
        await Expect(updated).ToHaveAttributeAsync("datetime", "2026-12-01T00:00:00.0000000+00:00");
        await Expect(pending).ToBeVisibleAsync();
        await Expect(confirmed).ToHaveCountAsync(0);
        await Expect(save).ToBeDisabledAsync();
        await Expect(sync).ToBeDisabledAsync();

        await refresh.PressAsync("Enter");
        await Expect(config).ToContainTextAsync("""["second","first"]""");
        await Expect(updated).ToHaveAttributeAsync("datetime", "2026-12-01T00:01:00.0000000+00:00");
        await Expect(pending).ToBeVisibleAsync();
        await Expect(confirmed).ToHaveCountAsync(0);
        await Expect(save).ToBeDisabledAsync();

        await refresh.PressAsync("Enter");
        await Expect(confirmed).ToBeVisibleAsync();
        await Expect(pending).ToHaveCountAsync(0);
        await Expect(config).ToContainTextAsync("""["first", "second"]""");
        await Expect(config).Not.ToContainTextAsync("/isolated-dashboard-fixtures/replaced");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(save).ToBeEnabledAsync();
        await Expect(sync).ToBeEnabledAsync();
        await CaptureAsync("jsonb-confirmed");

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string step)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"source-save-v4-{width}-{step}.png") });
        }
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Source_save_accepts_a_newer_catalog_without_claiming_save_confirmation(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("source-save-advanced", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/sources?sourceSaveReadback=advanced", english);
        var rows = page.Locator(".sources-list-scroll article");
        var panel = page.Locator("#source-config-panel");
        var save = panel.GetByRole(AriaRole.Button, new() { Name = Text("儲存來源", "Save source"), Exact = true });
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = Text("重新整理", "Refresh"), Exact = true });
        var pending = panel.GetByRole(AriaRole.Status).Filter(new() { HasText = Text("尚未從來源清單確認", "The catalog has not confirmed") });
        var newer = panel.GetByRole(AriaRole.Status).Filter(new() { HasText = Text("已有較新的紀錄，無法確認本次儲存", "has a newer record, so this save could not be confirmed") });
        var confirmed = page.GetByText(Text("來源設定已儲存，並已從清單讀回確認。", "Source configuration saved and confirmed in the catalog."), new() { Exact = true });
        var edit = rows.GetByRole(AriaRole.Button, new() { Name = Text("編輯", "Edit"), Exact = true });

        await edit.PressAsync("Enter");
        await save.PressAsync("Enter");
        await Expect(pending).ToBeVisibleAsync();
        await Expect(save).ToBeDisabledAsync();
        await Expect(edit).ToBeDisabledAsync();

        await refresh.PressAsync("Enter");
        await Expect(newer).ToBeVisibleAsync();
        await Expect(pending).ToHaveCountAsync(0);
        await Expect(confirmed).ToHaveCountAsync(0);
        await Expect(save).ToBeEnabledAsync();
        await Expect(edit).ToBeEnabledAsync();
        await Expect(rows.GetByRole(AriaRole.Button, new() { Name = "SYNTHETIC-CONFIG-ORIGINAL", Exact = true })).ToBeVisibleAsync();
        var details = page.Locator(".sources-split-layout .detail-panel");
        await Expect(details.Locator(".definition-grid time[datetime^='2026-12-01T00:02:00']")).ToHaveCountAsync(2);
        await Expect(details.Locator(".code-block").First).ToContainTextAsync("/isolated-dashboard-fixtures/source-contract");
        // Opening the authoritative record again does not resubmit the write.
        await edit.PressAsync("Enter");
        await Expect(panel.Locator("input").First).ToHaveValueAsync("SYNTHETIC-CONFIG-ORIGINAL");
        await Expect(panel.Locator("textarea").Nth(1)).ToHaveValueAsync(string.Empty);
        await Expect(newer).ToBeVisibleAsync();

        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData("unauthorized", "401")]
    [InlineData("forbidden", "403")]
    public async Task Source_save_readback_denial_clears_the_cached_details_and_confirmation(string scenario, string status)
    {
        await using var context = await _fixture.CreateContextAsync(new("source-save-readback-denied", 375, 812));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, $"/sources?sourceSaveReadback={scenario}", false);
        var rows = page.Locator(".sources-list-scroll article");
        var panel = page.Locator("#source-config-panel");
        var save = panel.GetByRole(AriaRole.Button, new() { Name = "儲存來源", Exact = true });
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = "重新整理", Exact = true });
        var pending = page.GetByRole(AriaRole.Status).Filter(new() { HasText = "尚未從來源清單確認" });

        await rows.GetByRole(AriaRole.Button, new() { Name = "編輯", Exact = true }).PressAsync("Enter");
        await panel.Locator("input").First.FillAsync("SYNTHETIC-ACKNOWLEDGED-SAVE");
        await save.PressAsync("Enter");
        await Expect(page.Locator(".sources-page-stack > [role=alert]")).ToContainTextAsync("503");
        await Expect(pending).ToBeVisibleAsync();

        await refresh.PressAsync("Enter");
        await Expect(page.Locator(".sources-page-stack > [role=alert]")).ToContainTextAsync(status);
        await Expect(pending).ToHaveCountAsync(0);
        await Expect(rows).ToHaveCountAsync(0);
        await Expect(page.Locator(".sources-detail-strip")).ToHaveCountAsync(0);
        await Expect(page.GetByText("來源設定已儲存，並已從清單讀回確認。", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(save).ToBeDisabledAsync();
    }
}
