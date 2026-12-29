using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Memories_review_labels_match_the_interface_while_the_original_values_and_dates_remain_intact(
        int width, int height, bool english)
    {
        var zoneId = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        await using var context = await _fixture.CreateContextAsync(new("memory-review-copy", width, height), zoneId);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/memories?inventoryLoad=true", english, member: true);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();

        var project = page.GetByLabel(Text("目前專案", "Current project"), new() { Exact = true });
        await Expect(project).ToHaveAttributeAsync("placeholder", Text("搜尋專案識別碼（支援部分文字）", "Search by project ID"));
        await project.FillAsync("textHu");
        const string projectId = "ContextHub";
        var suggestion = page.Locator(".project-suggestion-list").GetByRole(AriaRole.Button).Filter(new() { HasText = projectId });
        await Expect(suggestion).ToHaveCountAsync(1);
        await suggestion.PressAsync("Enter");
        await Expect(project).ToHaveValueAsync(projectId);
        await page.Locator(".filter-advanced > summary").PressAsync("Enter");
        await Expect(page.GetByLabel(Text("標籤", "Tags"), new() { Exact = true }))
            .ToHaveAttributeAsync("placeholder", Text("標籤", "Tag"));

        var keyword = page.GetByLabel(Text("關鍵字", "Keyword"), new() { Exact = true });
        await keyword.FillAsync("LOAD-MEMORY-500");
        await keyword.PressAsync("Enter");
        var row = page.Locator(".memories-table tbody tr");
        await Expect(row).ToHaveCountAsync(1);
        await row.GetByRole(AriaRole.Button).PressAsync("Enter");
        var details = page.Locator(".memory-detail-definition-grid");
        await Expect(details.Locator("dt")).ToHaveTextAsync(english
            ? ["External key", "Project", "Source", "Importance", "Confidence", "Version", "Status", "Created", "Updated"]
            : ["外部鍵值", "專案", "來源", "重要性", "可信度", "版本", "狀態", "建立時間", "更新時間"]);
        await Expect(details.Locator("dd").Nth(0)).ToHaveTextAsync("load-memory-500");
        await Expect(details.Locator("dd").Nth(1)).ToHaveTextAsync(projectId);
        await Expect(details.Locator("time")).ToHaveCountAsync(2);
        foreach (var time in await details.Locator("time").AllAsync())
        {
            Assert.True(DateTimeOffset.TryParseExact(await time.GetAttributeAsync("datetime"), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var machineTime));
            await Expect(time).ToHaveTextAsync(TimeZoneInfo.ConvertTime(machineTime, zone)
                .ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture));
        }
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
        await details.ScrollIntoViewIfNeededAsync();
        await page.ScreenshotAsync(new()
        {
            Path = Path.Combine(_fixture.ArtifactDirectory, $"memory-review-copy-{width}-{Text("zh-Hant", "en")}.png")
        });

        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Operations_projection_and_assurance_copy_are_localized_without_enabling_controlled_reconciliation(
        int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("operations-guard-copy", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/operations?uiProfile=dense", english);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();

        var projection = page.GetByText(Text(
            "監控投影可從已提交的資料重建；同步落後或過期，不代表正式資料失效。",
            "Monitoring projections can be rebuilt from committed data; lag or staleness does not invalidate the authoritative data."),
            new() { Exact = true });
        await Expect(projection).ToBeVisibleAsync();
        var guard = page.GetByRole(AriaRole.Region, new()
        {
            Name = Text("受控完整核對", "Controlled full reconciliation"),
            Exact = true
        });
        var warning = guard.Locator(".high-risk-operation-warning");
        await Expect(warning).ToHaveTextAsync(Text(
            "尚未取得伺服器的驗證判定，操作保持停用。前端不會自行推定或降低驗證要求。",
            "This action stays disabled until the server returns an assurance decision. The interface does not infer or lower the requirements."));
        await Expect(guard.Locator("dd").First).ToHaveTextAsync(Text("等待伺服器的驗證政策", "Waiting for server policy"));
        await Expect(guard.GetByRole(AriaRole.Button, new() { Name = Text("啟動受控核對", "Start controlled reconciliation"), Exact = true }))
            .ToBeDisabledAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
        await guard.ScrollIntoViewIfNeededAsync();
        await page.ScreenshotAsync(new()
        {
            Path = Path.Combine(_fixture.ArtifactDirectory, $"operations-guard-copy-{width}-{Text("zh-Hant", "en")}.png")
        });

        string Text(string zh, string en) => english ? en : zh;
    }
}
