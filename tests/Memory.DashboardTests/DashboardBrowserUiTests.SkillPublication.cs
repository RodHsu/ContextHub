using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(1366, 768, false)]
    [InlineData(390, 844, false)]
    [InlineData(1366, 768, true)]
    [InlineData(390, 844, true)]
    public async Task Skills_Should_Publish_Ordinary_And_Explicitly_Reviewed_Drafts_And_Clear_Evidence_On_Selection(
        int width, int height, bool approveWaiver)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("skills-publication", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/skills?skillPublicationFixture=true");

        var ordinary = page.GetByText("Publication fixture ordinary", new() { Exact = true });
        var risky = page.GetByText("Publication fixture risky", new() { Exact = true });
        var prepare = page.GetByRole(AriaRole.Button, new() { Name = "準備發布", Exact = true });
        var panel = page.Locator("#skill-publish-panel");
        var publish = panel.GetByRole(AriaRole.Button, new() { Name = "發布版本", Exact = true });

        await ordinary.ClickAsync();
        await prepare.ClickAsync();
        await publish.ClickAsync();
        await Expect(page.GetByText("已確認發布版本", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Row).Filter(new() { HasText = "1.0.0" })).ToContainTextAsync("Published");

        await risky.ClickAsync();
        await prepare.ClickAsync();
        await publish.ClickAsync();
        await Expect(panel).ToContainTextAsync("此版本需要核准證據。");
        await panel.GetByLabel("核准參照", new() { Exact = true }).FillAsync("old-synthetic-reference");
        var waiver = panel.GetByRole(AriaRole.Checkbox, new() { Name = "核准沙箱自我測試豁免", Exact = true });
        await waiver.CheckAsync();

        await ordinary.ClickAsync();
        await Expect(panel).ToHaveCountAsync(0);
        await risky.ClickAsync();
        await prepare.ClickAsync();
        var evidence = panel.GetByLabel("使用既有核准證據", new() { Exact = true });
        await evidence.CheckAsync();
        if (width <= 600)
        {
            var columns = await panel.Locator("#skill-publish-evidence").EvaluateAsync<string>("element => getComputedStyle(element).gridTemplateColumns");
            Assert.Single(columns.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
        var reference = panel.GetByLabel("核准參照", new() { Exact = true });
        await Expect(reference).ToHaveValueAsync("");
        await Expect(waiver).Not.ToBeCheckedAsync();
        await waiver.CheckAsync();
        await evidence.UncheckAsync();
        await Expect(waiver).ToHaveCountAsync(0);
        await evidence.CheckAsync();
        await Expect(waiver).Not.ToBeCheckedAsync();
        if (approveWaiver)
        {
            await waiver.FocusAsync();
            await waiver.PressAsync("Space");
            await Expect(waiver).ToBeCheckedAsync();
        }
        await reference.FillAsync("current-synthetic-reference");
        await panel.GetByLabel("核准理由", new() { Exact = true }).FillAsync("Synthetic approval review");
        await publish.ClickAsync();

        var published = page.GetByText("已確認發布版本", new() { Exact = false });
        await Expect(published).ToContainTextAsync(approveWaiver ? "回執載有沙箱自我測試豁免" : "並取得核准紀錄");
        await Expect(page.GetByRole(AriaRole.Row).Filter(new() { HasText = "2.0.0" })).ToContainTextAsync("Published");
    }
}
