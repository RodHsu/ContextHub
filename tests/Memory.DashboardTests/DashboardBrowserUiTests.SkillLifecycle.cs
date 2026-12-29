using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(1366, 768)]
    [InlineData(390, 844)]
    public async Task Skill_Lifecycle_Should_Confirm_Pinned_Changes_And_Recover_The_Verified_Default(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("skills-lifecycle-confirmation", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/skills?skillLifecycleFixture=true");

        var alpha = page.GetByText("Lifecycle fixture alpha", new() { Exact = true });
        var beta = page.GetByText("Lifecycle fixture beta", new() { Exact = true });
        await alpha.ClickAsync();

        var original = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "1.0.0" });
        var replacement = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "2.0.0" });
        var panel = page.Locator("#skill-version-change-panel");
        var reason = panel.Locator("textarea[name=Reason]");
        await Expect(original).ToContainTextAsync("已發布");
        await Expect(original.GetByRole(AriaRole.Cell).First).ToContainTextAsync("預設版本");
        await Expect(replacement.GetByRole(AriaRole.Cell).First).Not.ToContainTextAsync("預設版本");

        await original.GetByRole(AriaRole.Button, new() { Name = "撤銷", Exact = true }).ClickAsync();
        await Expect(panel.Locator("dt").Filter(new() { HasText = "Agent 技能" })).ToBeVisibleAsync();
        await Expect(panel.Locator("dd").GetByText("Lifecycle fixture alpha", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(panel).ToContainTextAsync("1.0.0");
        await Expect(reason).ToHaveAttributeAsync("maxlength", "500");
        await reason.FillAsync("Synthetic revoked-version enquiry to abandon");
        await Expect(original).ToContainTextAsync("已發布");
        await panel.GetByRole(AriaRole.Button, new() { Name = "取消", Exact = true }).ClickAsync();
        await Expect(panel).ToHaveCountAsync(0);
        await Expect(original).ToContainTextAsync("已發布");
        await Expect(original.GetByRole(AriaRole.Cell).First).ToContainTextAsync("預設版本");

        var deprecate = original.GetByRole(AriaRole.Button, new() { Name = "標示為淘汰", Exact = true });
        await deprecate.ClickAsync();
        await Expect(reason).ToHaveValueAsync(string.Empty);
        await reason.FillAsync("Synthetic reason for the previous selection");
        await beta.ClickAsync();
        await Expect(panel).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Row).Filter(new() { HasText = "3.0.0" }).GetByRole(AriaRole.Cell).First).ToContainTextAsync("預設版本");
        await alpha.ClickAsync();

        await replacement.GetByRole(AriaRole.Button, new() { Name = "設為預設版本", Exact = true }).ClickAsync();
        await Expect(panel).ToContainTextAsync("2.0.0");
        await Expect(reason).ToHaveCountAsync(0);
        await Expect(original.GetByRole(AriaRole.Cell).First).ToContainTextAsync("預設版本");
        await Expect(replacement.GetByRole(AriaRole.Cell).First).Not.ToContainTextAsync("預設版本");
        await panel.GetByRole(AriaRole.Button, new() { Name = "確認設為預設版本", Exact = true }).ClickAsync();

        var status = panel.GetByRole(AriaRole.Status);
        await Expect(status).ToContainTextAsync("正式讀回顯示版本 2.0.0 為預設版本。");
        await Expect(panel.Locator("[data-skill-observed-default]")).ToContainTextAsync("2.0.0");
        await Expect(original.GetByRole(AriaRole.Cell).First).Not.ToContainTextAsync("預設版本");
        await Expect(replacement.GetByRole(AriaRole.Cell).First).ToContainTextAsync("預設版本");

        await panel.GetByRole(AriaRole.Button, new() { Name = "完成", Exact = true }).ClickAsync();
        await deprecate.ClickAsync();
        await Expect(panel).ToContainTextAsync("1.0.0");
        await Expect(reason).ToHaveValueAsync(string.Empty);
        await Expect(original).ToContainTextAsync("已發布");
        await reason.FillAsync("Synthetic deprecation evidence");
        await panel.GetByRole(AriaRole.Button, new() { Name = "確認標記為過時", Exact = true }).ClickAsync();
        await Expect(status).ToContainTextAsync("已確認版本 1.0.0 已標記為過時。");
        await Expect(original).ToContainTextAsync("已淘汰");
        await Expect(replacement).ToContainTextAsync("已發布");
        await Expect(replacement.GetByRole(AriaRole.Cell).First).ToContainTextAsync("預設版本");
    }

    [Theory]
    [InlineData("alpha", "1.0.0", "2.0.0")]
    [InlineData("beta", "3.0.0", "未設定")]
    public async Task Skill_Lifecycle_Should_Verify_Archive_And_The_Settled_Default(
        string fixture, string version, string expectedDefault)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new($"skills-archive-{fixture}", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/skills?skillLifecycleFixture=true");
        await page.GetByRole(AriaRole.Button, new() { Name = $"Lifecycle fixture {fixture}", Exact = true }).ClickAsync();

        var original = page.GetByRole(AriaRole.Row).Filter(new() { HasText = version });
        var archiveButton = original.GetByRole(AriaRole.Button, new() { Name = "歸檔", Exact = true });
        var panel = page.Locator("#skill-version-change-panel");
        var reason = panel.GetByLabel("變更理由（不要輸入秘密）");
        var status = panel.GetByRole(AriaRole.Status);
        var observedDefault = panel.Locator("[data-skill-observed-default]");
        await Expect(original).ToContainTextAsync("已發布");
        await Expect(archiveButton).ToHaveCountAsync(0);

        await original.GetByRole(AriaRole.Button, new() { Name = "標示為淘汰", Exact = true }).ClickAsync();
        await reason.FillAsync("Synthetic archive preparation");
        await panel.GetByRole(AriaRole.Button, new() { Name = "確認標記為過時", Exact = true }).ClickAsync();
        await Expect(original).ToContainTextAsync("已淘汰");
        await Expect(original.GetByRole(AriaRole.Cell).First).ToContainTextAsync("預設版本");
        await panel.GetByRole(AriaRole.Button, new() { Name = "完成", Exact = true }).ClickAsync();

        await archiveButton.PressAsync("Enter");
        await Expect(panel).ToContainTextAsync("歸檔版本");
        await Expect(panel).ToContainTextAsync("清除預設");
        await Expect(reason).ToHaveValueAsync(string.Empty);
        await Expect(reason).ToHaveAttributeAsync("required", string.Empty);
        await Expect(original).ToContainTextAsync("已淘汰");
        await reason.FillAsync("Synthetic archive evidence");
        await panel.GetByRole(AriaRole.Button, new() { Name = "確認歸檔", Exact = true }).ClickAsync();

        var prefix = fixture == "alpha" ? "正式讀回顯示" : "已確認";
        await Expect(status).ToContainTextAsync($"{prefix}版本 {version} 已歸檔。");
        await Expect(observedDefault).ToHaveTextAsync(expectedDefault);
        await Expect(original).ToContainTextAsync("已歸檔");
        await Expect(original.GetByRole(AriaRole.Cell).First).Not.ToContainTextAsync("預設版本");
        await Expect(archiveButton).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Skill_Lifecycle_Should_Archive_Draft_And_Revoked_Versions_Without_Changing_The_Default()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("skills-archive-nondefault", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/skills?skillLifecycleFixture=true");
        await page.GetByRole(AriaRole.Button, new() { Name = "Lifecycle fixture beta", Exact = true }).ClickAsync();

        var panel = page.Locator("#skill-version-change-panel");
        foreach (var (version, initialStatus) in new[] { ("4.0.0", "草稿"), ("2.0.0", "已撤銷") })
        {
            var row = page.GetByRole(AriaRole.Row).Filter(new() { HasText = version });
            await Expect(row).ToContainTextAsync(initialStatus);
            await row.GetByRole(AriaRole.Button, new() { Name = "歸檔", Exact = true }).ClickAsync();
            await panel.GetByLabel("變更理由（不要輸入秘密）").FillAsync("Synthetic archive evidence");
            await panel.GetByRole(AriaRole.Button, new() { Name = "確認歸檔", Exact = true }).ClickAsync();
            await Expect(panel.GetByRole(AriaRole.Status)).ToHaveTextAsync($"已確認版本 {version} 已歸檔。");
            await Expect(panel.Locator("[data-skill-observed-default]")).ToHaveTextAsync("3.0.0");
            await Expect(row).ToContainTextAsync("已歸檔");
            await panel.GetByRole(AriaRole.Button, new() { Name = "完成", Exact = true }).ClickAsync();
        }
    }
}
