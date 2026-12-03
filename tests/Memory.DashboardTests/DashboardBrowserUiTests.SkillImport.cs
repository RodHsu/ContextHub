using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(1366, 768)]
    [InlineData(390, 844)]
    public async Task Skill_Import_Should_Require_A_New_Preview_After_An_Edit_And_Recover_The_Same_Draft(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("skills-import-confirmation", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/skills?skillImportFixture=true");
        var panel = page.Locator("#skill-import-panel");
        await FillSkillImportFixtureAsync(panel);
        var preview = panel.GetByRole(AriaRole.Button, new() { Name = "Preview", Exact = true });
        var confirm = panel.GetByRole(AriaRole.Button, new() { Name = "建立 Draft", Exact = true });
        var details = panel.Locator("#skill-import-preview");

        await preview.PressAsync("Enter");
        await Expect(confirm).ToBeEnabledAsync();
        await Expect(details).ToBeVisibleAsync();

        await panel.Locator("input[name=Version]").FillAsync("2.0.0");
        await Expect(details).ToHaveCountAsync(0);
        await Expect(panel.GetByRole(AriaRole.Status)).Not.ToContainTextAsync("預覽已完成");
        await preview.ClickAsync();
        await Expect(details).ToContainTextAsync("2.0.0");

        await confirm.ClickAsync();
        await Expect(panel.GetByRole(AriaRole.Status)).ToContainTextAsync("尚未確認匯入結果");
        var retry = panel.GetByRole(AriaRole.Button, new() { Name = "重試同一筆匯入", Exact = true });
        await retry.ClickAsync();
        await Expect(panel.GetByRole(AriaRole.Status)).ToContainTextAsync("相同內容已存在於版本 2.0.0");

        var row = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "2.0.0" });
        await Expect(row).ToContainTextAsync("Draft");
        await Expect(row).Not.ToContainTextAsync("Published");
    }

    private static async Task FillSkillImportFixtureAsync(ILocator panel)
    {
        await panel.Locator("input[name=StableKey]").FillAsync("synthetic-draft");
        await panel.Locator("input[name=Name]").FillAsync("Synthetic draft");
        await panel.Locator("input[name=Version]").FillAsync("1.0.0");
        await panel.Locator("input[name=License]").FillAsync("MIT");
        await panel.Locator("[name=Description]").FillAsync("Synthetic import check");
        await panel.Locator("[name=WhenToUse]").FillAsync("For the isolated browser check");
        await panel.Locator("[name=SourceRef]").FillAsync("fixture:synthetic-import");
        await panel.Locator("textarea[name=SkillMarkdown]").FillAsync(
            "---\nname: Synthetic draft\ndescription: Synthetic import check\n---\n# Test\nSynthetic text only.");
    }
}
