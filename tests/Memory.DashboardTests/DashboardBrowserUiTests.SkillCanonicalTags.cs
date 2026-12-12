using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Skill_Canonical_Tag_Pagers_Use_The_Selected_Language_And_Reach_Record_500(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("skill-tag-pagination", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/skills?skillCanonicalTagFixture=true&skillTagPageLoad=true", english);
        await page.GetByRole(AriaRole.Button, new() { Name = "Execution audit fixture skill", Exact = true }).PressAsync("Enter");
        var panel = page.GetByRole(AriaRole.Region, new() { Name = english ? "Canonical tag bindings" : "Canonical tag 綁定", Exact = true });
        await panel.Locator(":scope > label > select").SelectOptionAsync("dashboard-test");

        await AssertPaginationAsync(english ? "Tag binding pagination" : "標籤綁定分頁", "LOAD-TAG",
            english ? "Next tag page" : "下頁標籤", english ? "Previous tag page" : "上頁標籤");
        await AssertPaginationAsync(english ? "Removed tag pagination" : "已移除標籤分頁", "LOAD-REMOVED-TAG",
            english ? "Next page" : "下頁", english ? "Previous page" : "上頁");
        await RecordInventoryLoadAsync(page, "skills", width, english, 50, "tag-pagination-last");

        async Task AssertPaginationAsync(string region, string prefix, string nextName, string previousName)
        {
            var navigation = panel.GetByRole(AriaRole.Navigation, new() { Name = region, Exact = true });
            var next = navigation.GetByRole(AriaRole.Button, new() { Name = nextName, Exact = true });
            var previous = navigation.GetByRole(AriaRole.Button, new() { Name = previousName, Exact = true });
            var rows = panel.GetByRole(AriaRole.Listitem).Filter(new() { HasText = prefix });
            await Expect(previous).ToBeDisabledAsync();
            await next.FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            await Expect(next).ToHaveAttributeAsync("aria-disabled", "true");
            await Expect(next).ToBeFocusedAsync();
            await page.Keyboard.PressAsync("Enter");
            await Expect(rows.First).ToContainTextAsync($"{prefix}-026");
            await Expect(next).ToBeFocusedAsync();
            await previous.PressAsync("Enter");
            await Expect(rows.First).ToContainTextAsync($"{prefix}-001");
            await Expect(previous).ToBeFocusedAsync();
            await ReadInventoryPagesAsync(rows, next, prefix, 25);
            await Expect(next).ToBeDisabledAsync();
            await Expect(next).ToBeFocusedAsync();
            await page.Keyboard.PressAsync("Enter");
            await Expect(rows.Last).ToContainTextAsync($"{prefix}-500");
            await page.Keyboard.PressAsync("Shift+Tab");
            await Expect(previous).ToBeFocusedAsync();
        }
    }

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
