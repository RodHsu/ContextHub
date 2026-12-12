using System.Text.Json;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Retention_500_should_keep_preview_receipt_and_draft_through_history_failure(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("retention-readback", width, height));
        await context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/retention?domainLoad=retention&retentionReadbackFixture=true", english);
        await page.GetByLabel(english ? "Candidate limit per group" : "每類候選上限").SelectOptionAsync("500");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Generate retention list" : "產生整理清單", Exact = true }).PressAsync("Enter");
        var table = page.Locator(".retention-table-shell tbody");
        await Expect(table.GetByRole(AriaRole.Row)).ToHaveCountAsync(501);
        await page.GetByLabel(english ? "Search retention candidates" : "搜尋整理候選").FillAsync("LOAD-RETENTION-500");
        await Expect(table.GetByRole(AriaRole.Row)).ToHaveCountAsync(1);
        await Expect(table.GetByRole(AriaRole.Row)).ToContainTextAsync(english ? "Hits" : "命中");
        await table.GetByRole(AriaRole.Button, new() { NameRegex = new("^LOAD-RETENTION-500") }).PressAsync("Enter");
        var note = page.GetByLabel(english ? "Review note" : "審核備註");
        const string draft = "保留第 500 筆 / Preserve candidate 500 for review";
        await note.FillAsync(draft);
        await note.PressAsync("Tab");
        var pane = page.Locator(".retention-command-panel");
        var preview = pane.GetByRole(AriaRole.Button, new() { Name = english ? "Preview deletion" : "預覽刪除", Exact = true });
        var refresh = pane.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh history" : "重新讀取歷史", Exact = true });
        var receipt = pane.Locator(".retention-run-receipt[role=status]");
        var commandError = pane.Locator(".retention-run-error[role=alert]");
        var historyError = pane.Locator(".retention-history-error[role=alert]");

        await preview.ClickAsync();
        try
        {
            await Expect(commandError).ToContainTextAsync("503", new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-preview-feedback");
            throw;
        }
        await Expect(receipt).ToContainTextAsync(english ? "Last confirmed retention run" : "最近確認的整理作業");
        await Expect(receipt).ToContainTextAsync("789e1000-0000-0000-0000-000000000001");
        await Expect(note).ToHaveValueAsync(draft);
        await CaptureAsync("preview-command-error");

        await preview.ClickAsync();
        await Expect(commandError).ToHaveCountAsync(0);
        await Expect(historyError).ToContainTextAsync("503");
        await Expect(receipt).ToContainTextAsync(english ? "Preview deletion" : "預覽刪除");
        await Expect(receipt).ToContainTextAsync("789e1000-0000-0000-0000-000000000002");
        await Expect(receipt.Locator("time")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        await Expect(note).ToHaveValueAsync(draft);
        await historyError.ScrollIntoViewIfNeededAsync();
        await CaptureAsync("confirmed-with-stale-history");

        await refresh.PressAsync("Enter");
        await Expect(historyError).ToHaveCountAsync(0);
        await Expect(receipt).ToContainTextAsync("789e1000-0000-0000-0000-000000000002");
        var currentAndHistoryTimes = pane.Locator(".retention-summary-grid time");
        await Expect(currentAndHistoryTimes).ToHaveCountAsync(2);
        await Expect(currentAndHistoryTimes.Last).ToHaveAttributeAsync("datetime", "2026-12-01T00:00:00.0000000+00:00");
        await Expect(note).ToHaveValueAsync(draft);
        await Expect(table.GetByRole(AriaRole.Row)).ToHaveCountAsync(1);
        await pane.GetByRole(AriaRole.Button, new() { Name = english ? "Copy retention plan" : "複製整理計畫", Exact = true }).PressAsync("Enter");
        await Expect(page.GetByText(english ? "Retention plan copied for review." : "已複製整理計畫，可供人工或 agent 審核。", new() { Exact = true })).ToBeVisibleAsync();
        using var plan = JsonDocument.Parse(await page.EvaluateAsync<string>("navigator.clipboard.readText()"));
        var candidate = Assert.Single(plan.RootElement.EnumerateArray());
        Assert.Equal("789e0000-0000-0000-0000-000000000500", candidate.GetProperty("memoryId").GetString());
        Assert.Equal(draft, candidate.GetProperty("note").GetString());
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);
        await CaptureAsync("history-recovered");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"retention-readback-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
