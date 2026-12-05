using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Fact]
    public async Task Skill_Canonical_Tag_Should_Assign_Remove_And_Restore_Within_The_Selected_Project()
    {
        const string skill = "Execution audit fixture skill";
        const string tag = "Release readiness";
        const string projectId = "dashboard-test";
        const string otherProjectId = "dashboard-test-secondary";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("skill-canonical-tags", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/skills?skillCanonicalTagFixture=true");
        await page.GetByRole(AriaRole.Button, new() { Name = skill, Exact = true }).ClickAsync();

        var panel = page.GetByRole(AriaRole.Region, new() { Name = "Canonical tag 綁定", Exact = true });
        var project = panel.Locator(":scope > label > select");
        var assignment = panel.GetByRole(AriaRole.Region, new() { Name = "新增標籤綁定", Exact = true });
        var candidate = assignment.GetByRole(AriaRole.Combobox);
        var noBindings = panel.GetByText("此專案目前沒有此 Skill 的有效標籤綁定。", new() { Exact = true });
        var remove = panel.GetByRole(AriaRole.Button, new() { Name = $"移除標籤 {tag}", Exact = true });
        var restore = panel.GetByRole(AriaRole.Button, new() { Name = $"恢復標籤 {tag}", Exact = true });
        var active = panel.GetByRole(AriaRole.Listitem).Filter(new()
        {
            Has = page.GetByRole(AriaRole.Button, new() { Name = $"移除標籤 {tag}", Exact = true })
        });
        var assign = panel.GetByRole(AriaRole.Button, new() { Name = "綁定標籤", Exact = true });

        await Expect(panel).ToBeVisibleAsync();
        await Expect(project.Locator($"option[value='{projectId}']")).ToHaveCountAsync(1);
        await project.SelectOptionAsync(projectId);
        await Expect(noBindings).ToBeVisibleAsync();
        await candidate.SelectOptionAsync(new SelectOptionValue { Label = tag });
        await assign.ClickAsync();
        await Expect(panel.GetByText("標籤已綁定。", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(active).ToContainTextAsync("修訂 8");

        await project.SelectOptionAsync(otherProjectId);
        await Expect(noBindings).ToBeVisibleAsync();
        await Expect(remove).ToHaveCountAsync(0);
        await Expect(candidate).ToBeDisabledAsync();
        await project.SelectOptionAsync(projectId);
        await Expect(active).ToContainTextAsync("修訂 8");

        await remove.ClickAsync();
        await Expect(panel.GetByText("已移除標籤。", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(noBindings).ToBeVisibleAsync();
        await Expect(restore).ToBeVisibleAsync();
        await restore.ClickAsync();
        await Expect(panel.GetByText("已恢復標籤。", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(active).ToContainTextAsync("修訂 10");
        await Expect(restore).ToHaveCountAsync(0);
    }
}
