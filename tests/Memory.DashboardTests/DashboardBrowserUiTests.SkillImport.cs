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
        await Expect(panel.GetByRole(AriaRole.Group, new() { Name = "技能匯入資料", Exact = true })).ToBeVisibleAsync();
        await FillSkillImportFixtureAsync(panel);
        var preview = panel.GetByRole(AriaRole.Button, new() { Name = "預覽", Exact = true });
        var confirm = panel.GetByRole(AriaRole.Button, new() { Name = "建立草稿", Exact = true });
        var details = panel.Locator("#skill-import-preview");

        await panel.Locator("textarea[name=SkillMarkdown]").EvaluateAsync("element => element.scrollIntoView({ block: 'center' })");
        await Expect(page.Locator(".topbar form button")).ToBeInViewportAsync(new() { Ratio = 1 });
        Assert.Equal(0, await page.EvaluateAsync<int>("window.scrollY"));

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
        await Expect(row).ToContainTextAsync("草稿");
        await Expect(row).Not.ToContainTextAsync("已發布");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_delayed_skill_import_refresh_keeps_the_newer_selection_intent(
        bool selectBeforeImport, bool openReviewBeforeImport)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("skill-import-selection", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/skills?skillImportFixture=true");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/skills?skillImportFixture=selection").ToString());
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        var import = page.Locator("#skill-import-panel");
        var existing = page.GetByRole(AriaRole.Button, new() { Name = "Publication fixture risky", Exact = true });
        var draft = page.GetByRole(AriaRole.Button, new() { Name = "Synthetic draft", Exact = true });
        var review = page.Locator("#skill-publish-panel");
        var reference = review.GetByLabel("核准參照", new() { Exact = true });

        await Expect(existing).ToBeVisibleAsync();
        if (selectBeforeImport)
            await existing.ClickAsync();
        if (openReviewBeforeImport)
            await OpenPublicationReviewAsync();
        await FillSkillImportFixtureAsync(import);
        await import.GetByRole(AriaRole.Button, new() { Name = "預覽", Exact = true }).PressAsync("Enter");
        await Expect(import.GetByRole(AriaRole.Status)).ToContainTextAsync("預覽已完成");
        await import.GetByRole(AriaRole.Button, new() { Name = "建立草稿", Exact = true }).ClickAsync();
        await Expect(import.GetByRole(AriaRole.Status)).ToContainTextAsync("尚未確認匯入結果");
        await import.GetByRole(AriaRole.Button, new() { Name = "重試同一筆匯入", Exact = true }).ClickAsync();
        await Expect(import.GetByRole(AriaRole.Status)).ToContainTextAsync("相同內容已存在於版本 1.0.0");
        await Expect(draft).ToHaveCountAsync(0);

        if (!selectBeforeImport)
            await existing.ClickAsync();
        if (!openReviewBeforeImport)
            await OpenPublicationReviewAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "匯出", Exact = true }).ClickAsync();

        await Expect(draft).ToBeVisibleAsync();
        if (openReviewBeforeImport)
        {
            await Expect(draft).ToHaveAttributeAsync("aria-current", "true");
            await Expect(review).ToHaveCountAsync(0);
        }
        else
        {
            await Expect(existing).ToHaveAttributeAsync("aria-current", "true");
            await Expect(review).ToContainTextAsync("發布 Publication fixture risky");
            await Expect(reference).ToHaveValueAsync("synthetic-review-reference");
            await draft.ClickAsync();
        }

        await Expect(page.GetByRole(AriaRole.Row).Filter(new() { HasText = "1.0.0" })).ToContainTextAsync("草稿");

        async Task OpenPublicationReviewAsync()
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "準備發布", Exact = true }).ClickAsync();
            await review.GetByLabel("使用既有核准證據", new() { Exact = true }).CheckAsync();
            await reference.FillAsync("synthetic-review-reference");
        }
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
