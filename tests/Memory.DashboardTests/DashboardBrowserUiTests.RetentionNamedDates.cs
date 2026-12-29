using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false, "Asia/Taipei", "2026/12/01 07:58:00", "2026/12/01 07:55:13")]
    [InlineData(1440, 900, true, "America/Los_Angeles", "2026/11/30 15:58:00", "2026/11/30 15:55:13")]
    public async Task Retention_named_dates_keep_utc_and_translate_review_hints_after_reload(
        int width, int height, bool english, string timeZone, string localCompletedAt, string localUpdatedAt)
    {
        var completedAt = new DateTimeOffset(2026, 11, 30, 23, 58, 0, TimeSpan.Zero);
        var candidateUpdatedAt = new DateTimeOffset(2026, 11, 30, 23, 55, 13, TimeSpan.Zero);
        await using var context = await _fixture.CreateContextAsync(new("retention-named-dates", width, height), timeZone);
        await context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/retention?domainLoad=retention&retentionReadbackFixture=true&retentionNamedDates=true", english);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();

        var pane = page.Locator(".retention-command-panel");
        var receipt = pane.Locator(".retention-run-receipt");
        var summary = pane.Locator(".retention-summary-grid");
        var details = page.Locator(".retention-detail-grid");
        var rows = page.Locator(".retention-table-shell tbody tr");
        var historyAt = NamedTime(summary, Text("最新歷史完成時間", "Latest history completion"));
        await Expect(receipt.Locator("time")).ToHaveCountAsync(0);
        await Expect(historyAt).ToHaveCountAsync(0);
        await page.GetByLabel(Text("每類候選上限", "Candidate limit per group"), new() { Exact = true }).SelectOptionAsync("500");
        // Use only the isolated classifier. No preview-deletion or apply operation is invoked.
        await page.GetByRole(AriaRole.Button, new() { Name = Text("產生整理清單", "Generate retention list"), Exact = true }).PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(501);
        await Expect(receipt).ToContainTextAsync("789e1000-0000-0000-0000-000000000001");
        await CheckTimeAsync(receipt.Locator("time"), completedAt, localCompletedAt);
        await CheckTimeAsync(NamedTime(summary, Text("候選結果完成時間", "Candidate result completed")), completedAt, localCompletedAt);
        await CheckTimeAsync(historyAt, completedAt, localCompletedAt);
        await page.GetByLabel(Text("搜尋整理候選", "Search retention candidates")).FillAsync("LOAD-RETENTION-500");
        await Expect(rows).ToHaveCountAsync(1);
        await rows.GetByRole(AriaRole.Button, new() { NameRegex = new("^LOAD-RETENTION-500") }).PressAsync("Enter");
        await Expect(details.GetByText("789e0000-0000-0000-0000-000000000500", new() { Exact = true })).ToBeVisibleAsync();
        await CheckTimeAsync(NamedTime(details, Text("更新時間", "Updated")), candidateUpdatedAt, localUpdatedAt);
        await Expect(page.GetByLabel(Text("審核備註", "Review note"), new() { Exact = true })).ToHaveAttributeAsync(
            "placeholder", Text("補充人工或自動判斷，例如保留理由、合併目標、刪除前需確認事項。",
                "Enter a reason to keep the item, a merge target, or things to verify before deletion."));
        await pane.GetByRole(AriaRole.Button, new() { Name = Text("複製整理計畫", "Copy retention plan"), Exact = true }).PressAsync("Enter");
        await Expect(page.GetByText(Text("已複製整理計畫，供人工或自動審核。", "Retention plan copied for review."),
            new() { Exact = true })).ToBeVisibleAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
        await details.ScrollIntoViewIfNeededAsync();
        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"retention-named-dates-{width}.png") });

        string Text(string zh, string en) => english ? en : zh;

        ILocator NamedTime(ILocator scope, string label)
            => scope.Locator("div").Filter(new() { Has = page.GetByText(label, new() { Exact = true }) }).Locator("dd time");

        static async Task CheckTimeAsync(ILocator time, DateTimeOffset expected, string visible)
        {
            await Expect(time).ToHaveAttributeAsync("datetime", expected.ToString("O", CultureInfo.InvariantCulture));
            await Expect(time).ToHaveTextAsync(visible);
        }
    }
}
