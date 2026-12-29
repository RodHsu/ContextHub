using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> WorkspaceNavigationViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        from member in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english, member };

    [Theory]
    [MemberData(nameof(WorkspaceNavigationViewports))]
    public async Task Workspace_search_chrome_localizes_results_and_opens_the_correct_route(int width, int height, bool english, bool member)
    {
        await using var context = await _fixture.CreateContextAsync(new("workspace-navigation", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/preferences", english, member);

        var launcher = page.GetByRole(AriaRole.Button, new() { Name = Text("搜尋功能", "Search features"), Exact = true });
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = Text("搜尋功能", "Search features"), Exact = true });
        var search = dialog.GetByRole(AriaRole.Searchbox, new() { Name = Text("輸入功能名稱、用途或路徑", "Enter a name, description, or route") });
        await launcher.FocusAsync();
        await page.Keyboard.PressAsync("Control+k");
        await Expect(dialog).ToBeVisibleAsync();
        await Expect(search).ToBeFocusedAsync();
        var status = dialog.GetByRole(AriaRole.Status);
        await using var initialStatus = await status.ElementHandleAsync(new() { Timeout = 2_000 });
        await Expect(status).ToHaveTextAsync(string.Empty);
        if (member)
        {
            await Expect(dialog.Locator("a[href='/agent-executions']")).ToHaveCountAsync(0);
            await search.FillAsync("/agent-executions");
        }
        else
        {
            await search.FillAsync("/agent-executions");
            var agent = dialog.Locator("a[href='/agent-executions']");
            await Expect(agent).ToContainTextAsync(Text("佇列、租約、重試與證據", "Queues, leases, retries, and evidence"), new() { Timeout = 2_000 });
            await search.FillAsync("no-matching-dashboard-feature");
            await Expect(dialog.Locator(".workspace-command-empty")).ToBeVisibleAsync();
            await search.FillAsync(Text("lease、retry", "retry"));
            await Expect(agent).ToBeVisibleAsync();
            await search.FillAsync("no-matching-dashboard-feature");
        }
        await Expect(dialog.Locator(".workspace-command-empty")).ToBeVisibleAsync();
        await CaptureAsync("no-results", dialog);
        await Expect(status).ToContainTextAsync(Text("找不到相符功能", "No matching features"), new() { Timeout = 2_000 });
        (await initialStatus.EvaluateAsync<bool>("node => node.isConnected && node === node.closest('dialog')?.querySelector('[role=status]')")).Should().BeTrue();

        await search.PressAsync("Escape");
        await Expect(dialog).ToBeHiddenAsync();
        await Expect(launcher).ToBeFocusedAsync();
        await launcher.ClickAsync();
        await Expect(search).ToBeFocusedAsync();
        await search.FillAsync(Text("檢查清單", "checklists"));
        var route = dialog.Locator(".command-route");
        await Expect(route).ToHaveCountAsync(1);
        await Expect(route).ToHaveAttributeAsync("href", "/project-work-items");
        await Expect(route).ToContainTextAsync(Text("專案待辦", "Project work items"));
        await search.PressAsync("Tab");
        await Expect(route).ToBeFocusedAsync();
        await CaptureAsync("keyboard-result", dialog);
        await route.PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(_fixture.BaseUri, "/project-work-items").ToString());
        await Expect(dialog).ToBeHiddenAsync();
        await page.ReloadAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene, ILocator region)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var fileName = $"workspace-navigation-{width}-{(english ? "en" : "zh-Hant")}-{(member ? "member" : "admin")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, fileName) });
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
            (await region.EvaluateAsync<int>("element => element.scrollWidth - element.clientWidth")).Should().BeInRange(0, 1);
        }
    }
}
