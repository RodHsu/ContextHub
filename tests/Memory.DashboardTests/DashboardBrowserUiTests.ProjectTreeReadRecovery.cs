using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Project_tree_denied_reload_discards_the_previous_selection_and_filter(bool mixedFailure)
    {
        await using var context = await _fixture.CreateContextAsync(new("project-tree-access-denied", 390, 844));
        var page = await context.NewPageAsync();
        var route = "/project-tree?domainLoad=projects&projectTreeReadRecovery=true&projectTreeReadDenied=true";
        await OpenInventoryLoadAsync(page, mixedFailure ? route + "&projectTreeReadMixedFailure=true" : route, english: true);
        var search = page.GetByRole(AriaRole.Textbox, new() { Name = "Search projects", Exact = true });
        var reload = page.GetByRole(AriaRole.Button, new() { Name = "Reload", Exact = true });
        await search.FillAsync("project-load-500");
        await page.Locator(".project-tree-row").GetByText("project-load-500", new() { Exact = true }).ClickAsync();
        await Expect(page.Locator(".project-tree-inspector-header code")).ToHaveTextAsync("project-load-500");
        await reload.ClickAsync();

        var alert = page.Locator(".project-tree-panel").GetByRole(AriaRole.Alert).Filter(new() { HasText = "403" });
        await Expect(alert).ToBeVisibleAsync();
        await Expect(search).ToHaveValueAsync(string.Empty);
        await Expect(page.Locator(".project-tree-row")).ToHaveCountAsync(0);
        await Expect(alert.GetByRole(AriaRole.Button, new() { Name = "Retry project tree", Exact = true })).ToHaveCountAsync(0);
        await reload.ClickAsync();
        await Expect(page.Locator(".project-tree-inspector-header code")).ToHaveTextAsync("project-load-001");
    }

    public static IEnumerable<object[]> ProjectTreeReadRecoveryCases =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(ProjectTreeReadRecoveryCases))]
    [InlineData(375, 800, false)]
    [InlineData(375, 800, true)]
    public async Task Project_tree_503_retries_and_restores_the_selected_project_and_collapsed_branch(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("project-tree-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/project-tree?domainLoad=projects&projectTreeReadRecovery=true", english);

        var tree = page.Locator(".project-tree-panel");
        var rows = tree.Locator(".project-tree-row");
        var project = rows.Filter(new() { Has = page.Locator("code").GetByText("project-load-500", new() { Exact = true }) });
        var branch = tree.Locator(".project-tree-branch").Filter(new() { Has = page.Locator("code").GetByText("project-load-003", new() { Exact = true }) });
        var expander = branch.Locator(".project-tree-expander");
        var search = page.GetByRole(AriaRole.Textbox, new() { Name = Text("搜尋專案", "Search projects"), Exact = true });
        var reload = page.GetByRole(AriaRole.Button, new() { Name = Text("重新載入", "Reload"), Exact = true });
        var inspector = page.Locator(".project-tree-inspector");
        var alert = tree.GetByRole(AriaRole.Alert).Filter(new() { HasText = "503" });

        await Expect(rows).ToHaveCountAsync(500);
        await expander.PressAsync("Enter");
        await Expect(expander).ToHaveAttributeAsync("aria-expanded", "false");
        await Expect(search).ToHaveAttributeAsync("placeholder", Text("輸入部分專案識別碼或顯示名稱", "Enter part of a project ID or display name"));
        await search.FillAsync("LOAD-500");
        await Expect(project).ToBeVisibleAsync();
        await search.FillAsync("project-load-500");
        await project.PressAsync("Enter");
        await Expect(inspector.Locator(".project-tree-inspector-header code")).ToHaveTextAsync("project-load-500");
        await reload.ClickAsync();

        try
        {
            await Expect(alert).ToBeVisibleAsync(new() { Timeout = 3_000 });
        }
        catch (PlaywrightException)
        {
            await Expect(tree.Locator(".project-tree-state.is-error")).ToBeVisibleAsync();
            await CaptureAsync("failure-baseline");
            throw;
        }
        await Expect(rows).ToHaveCountAsync(0);
        await Expect(inspector.Locator(".project-tree-quick-links")).ToHaveCountAsync(0);
        await Expect(page.Locator(".project-tree-metrics .metric-value").First).ToHaveTextAsync("—");
        await Expect(alert).Not.ToContainTextAsync("SYNTHETIC-TREE-HIERARCHY-DIAGNOSTIC");
        var retry = alert.GetByRole(AriaRole.Button, new() { Name = Text("重試讀取專案樹", "Retry project tree"), Exact = true });
        await Expect(retry).ToBeFocusedAsync();
        await CaptureAsync("failure");

        if (english) await retry.ClickAsync();
        else await page.Keyboard.PressAsync("Enter");
        await Expect(project).ToBeFocusedAsync();
        await Expect(project).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(search).ToHaveValueAsync("project-load-500");
        await Expect(inspector.Locator(".project-tree-inspector-header code")).ToHaveTextAsync("project-load-500");
        await Expect(inspector.Locator("time").First).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        await Expect(inspector.Locator("a[href='/project-information?projectId=project-load-500']")).ToBeVisibleAsync();
        await CaptureAsync("readback");
        await search.FillAsync(string.Empty);
        await Expect(expander).ToHaveAttributeAsync("aria-expanded", "false");
        await Expect(rows).ToHaveCountAsync(499);

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var file = $"project-tree-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, file) });
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
            if (scene is "failure" or "readback")
            {
                var cardsFit = await page.Locator(".project-tree-metrics").EvaluateAsync<bool>("""
                    grid => [...grid.children].every(card => {
                        const box = card.getBoundingClientRect();
                        return [...card.children].every(content => {
                            const inner = content.getBoundingClientRect();
                            return inner.top >= box.top && inner.bottom <= box.bottom + 1;
                        });
                    })
                    """);
                cardsFit.Should().BeTrue();
            }
        }
    }
}
