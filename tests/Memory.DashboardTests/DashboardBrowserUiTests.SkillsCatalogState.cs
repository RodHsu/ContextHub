using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> SkillCatalogViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(SkillCatalogViewports))]
    public async Task Skills_500_catalog_distinguishes_read_failures_and_confirmed_empty(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("skills-catalog-state", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/skills?domainLoad=skills&skillCatalogState=true", english);
        var body = page.Locator(".skills-page-body");
        var metrics = body.Locator(".metric-grid").First.Locator(".metric-value-inline");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        var previewIndex = page.GetByRole(AriaRole.Button, new() { Name = english ? "Rebuild and activate index" : "重建並啟用索引", Exact = true });
        var error = body.GetByRole(AriaRole.Alert).Filter(new() { HasText = "503" });
        var empty = body.GetByRole(AriaRole.Status).Filter(new() { HasText = english ? "No skills yet" : "尚無登錄技能" });
        var auditEmpty = body.GetByText(english ? "No execution resolutions yet." : "尚無執行選用紀錄。", new() { Exact = true });
        var indexEmpty = body.GetByText(english ? "No search index generations yet." : "尚無搜尋索引版本。", new() { Exact = true });
        var rows = body.Locator(".credential-name-button");
        var selected = rows.Last;
        await Expect(error).ToBeVisibleAsync();
        try
        {
            await Expect(metrics).ToHaveTextAsync(["—", "—", "—", "—"], new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-false-zero", metrics.First);
            throw;
        }
        await Expect(empty).ToHaveCountAsync(0);
        await Expect(auditEmpty).ToHaveCountAsync(0);
        await Expect(indexEmpty).ToHaveCountAsync(0);
        var telemetryRows = body.Locator("table").First.Locator("tbody tr");
        await Expect(telemetryRows).ToHaveCountAsync(0);
        await CaptureAsync("initial-failure", metrics.First);
        await previewIndex.PressAsync("Enter");
        await Expect(indexEmpty).ToBeVisibleAsync();
        await Expect(error).ToBeVisibleAsync();
        var preview = body.Locator("section[aria-labelledby=skill-index-switch-heading]");
        await preview.GetByRole(AriaRole.Button, new() { Name = english ? "Cancel" : "取消", Exact = true }).PressAsync("Enter");
        await Expect(indexEmpty).ToBeVisibleAsync();
        await previewIndex.PressAsync("Enter");
        await Expect(body.Locator("[data-skill-index-status]")).ToContainTextAsync(english
            ? "Could not verify the index state"
            : "目前無法確認索引狀態");
        await Expect(indexEmpty).ToHaveCountAsync(0);
        await refresh.PressAsync("Enter");
        await Expect(empty).ToBeVisibleAsync();
        await Expect(auditEmpty).ToBeVisibleAsync();
        await Expect(metrics).ToHaveTextAsync(["0", "0", "0", "—"]);
        await Expect(telemetryRows).ToHaveCountAsync(3);
        await Expect(error).ToHaveCountAsync(0);
        await CaptureAsync("confirmed-empty", empty);
        await refresh.PressAsync("Enter");
        await Expect(error).ToBeVisibleAsync();
        await Expect(empty).ToHaveCountAsync(0);
        await Expect(auditEmpty).ToHaveCountAsync(0);
        await Expect(indexEmpty).ToBeVisibleAsync();
        await Expect(metrics).ToHaveTextAsync(["—", "—", "—", "—"]);
        await Expect(telemetryRows).ToHaveCountAsync(0);
        await refresh.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(500);
        await Expect(metrics.First).ToHaveTextAsync("500");
        await selected.PressAsync("Enter");
        await Expect(selected).ToHaveAttributeAsync("aria-current", "true");
        await Expect(body.Locator(".subpanel-title").Filter(new() { HasText = "LOAD-SKILL-500" })).ToBeVisibleAsync();
        await CaptureAsync("last-skill", selected);

        await refresh.PressAsync("Enter");
        await Expect(error).ToBeVisibleAsync();
        await Expect(rows).ToHaveCountAsync(500);
        await Expect(selected).ToHaveAttributeAsync("aria-current", "true");
        await Expect(empty).ToHaveCountAsync(0);
        await refresh.PressAsync("Enter");
        await Expect(body.GetByRole(AriaRole.Alert).Filter(new() { HasText = "502" })).ToBeVisibleAsync();
        await Expect(indexEmpty).ToBeVisibleAsync();
        await refresh.PressAsync("Enter");
        await Expect(body.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        await Expect(selected).ToHaveAttributeAsync("aria-current", "true");
        var widths = await page.Locator("html, main").EvaluateAllAsync<int[]>("elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        widths.Should().OnlyContain(value => value >= 0 && value <= 1);

        async Task CaptureAsync(string scene, ILocator target)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await target.ScrollIntoViewIfNeededAsync();
            var file = $"skill-catalog-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, file) });
        }
    }
}
