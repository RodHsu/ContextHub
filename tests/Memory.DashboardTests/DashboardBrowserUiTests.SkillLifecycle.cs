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
        await Expect(original).ToContainTextAsync("Published");
        await Expect(original).ToContainTextAsync("Default");
        await Expect(replacement).Not.ToContainTextAsync("Default");

        await original.GetByRole(AriaRole.Button, new() { Name = "Revoke", Exact = true }).ClickAsync();
        await Expect(panel).ToContainTextAsync("1.0.0");
        await Expect(reason).ToHaveAttributeAsync("maxlength", "500");
        await reason.FillAsync("Synthetic revoked-version enquiry to abandon");
        await Expect(original).ToContainTextAsync("Published");
        await panel.GetByRole(AriaRole.Button, new() { Name = "取消", Exact = true }).ClickAsync();
        await Expect(panel).ToHaveCountAsync(0);
        await Expect(original).ToContainTextAsync("Published");
        await Expect(original).ToContainTextAsync("Default");

        var deprecate = original.GetByRole(AriaRole.Button, new() { Name = "Deprecate", Exact = true });
        await deprecate.ClickAsync();
        await Expect(reason).ToHaveValueAsync(string.Empty);
        await reason.FillAsync("Synthetic reason for the previous selection");
        await beta.ClickAsync();
        await Expect(panel).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Row).Filter(new() { HasText = "3.0.0" })).ToContainTextAsync("Default");
        await alpha.ClickAsync();

        await replacement.GetByRole(AriaRole.Button, new() { Name = "Set default", Exact = true }).ClickAsync();
        await Expect(panel).ToContainTextAsync("2.0.0");
        await Expect(reason).ToHaveCountAsync(0);
        await Expect(original).ToContainTextAsync("Default");
        await Expect(replacement).Not.ToContainTextAsync("Default");
        await panel.GetByRole(AriaRole.Button, new() { Name = "確認設為預設版本", Exact = true }).ClickAsync();

        var status = panel.GetByRole(AriaRole.Status);
        await Expect(status).ToContainTextAsync("正式讀回顯示版本 2.0.0 為預設版本。");
        await Expect(panel.Locator("[data-skill-observed-default]")).ToContainTextAsync("2.0.0");
        await Expect(original).Not.ToContainTextAsync("Default");
        await Expect(replacement).ToContainTextAsync("Default");

        await panel.GetByRole(AriaRole.Button, new() { Name = "完成", Exact = true }).ClickAsync();
        await deprecate.ClickAsync();
        await Expect(panel).ToContainTextAsync("1.0.0");
        await Expect(reason).ToHaveValueAsync(string.Empty);
        await Expect(original).ToContainTextAsync("Published");
        await reason.FillAsync("Synthetic deprecation evidence");
        await panel.GetByRole(AriaRole.Button, new() { Name = "確認標記為過時", Exact = true }).ClickAsync();
        await Expect(status).ToContainTextAsync("已確認版本 1.0.0 已標記為過時。");
        await Expect(original).ToContainTextAsync("Deprecated");
        await Expect(replacement).ToContainTextAsync("Published");
        await Expect(replacement).ToContainTextAsync("Default");
    }
}
