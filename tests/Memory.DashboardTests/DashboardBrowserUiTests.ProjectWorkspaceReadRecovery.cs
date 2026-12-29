using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Fact]
    public async Task Workspace_malformed_hierarchy_does_not_display_a_partial_result()
    {
        await using var context = await _fixture.CreateContextAsync(new("project-workspace-malformed-hierarchy", 390, 844));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/project-information?projectId=project-load-500&projectWorkspaceReadRecovery=true&projectMalformedHierarchy=true",
            english: true, member: true);

        var alert = page.GetByRole(AriaRole.Alert).GetByText("Could not read project workspace", new() { Exact = true });
        await Expect(alert).ToBeVisibleAsync();
        var editor = page.Locator(".project-editor");
        await Expect(editor.Locator("input")).ToHaveValueAsync(string.Empty);
        await Expect(editor.Locator("textarea")).ToHaveValueAsync(string.Empty);
        await Expect(page.Locator(".project-facts time")).ToHaveCountAsync(0);
        await Expect(page.Locator(".lifecycle-status")).ToContainTextAsync("Not loaded");
        await editor.GetByRole(AriaRole.Button, new() { Name = "Retry project read", Exact = true }).ClickAsync();
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(editor.Locator("textarea")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^LOAD-PROJECT-DETAIL-500"));
    }

    public static IEnumerable<object[]> ProjectWorkspaceReadRecoveryCases =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        from member in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english, member };

    [Theory]
    [MemberData(nameof(ProjectWorkspaceReadRecoveryCases))]
    public async Task Workspace_hierarchy_failure_retries_the_same_selected_project(int width, int height, bool english, bool member)
    {
        const string project = "project-load-500";
        await using var context = await _fixture.CreateContextAsync(new("project-workspace-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, $"/project-information?projectId={project}&projectWorkspaceReadRecovery=true", english, member);

        var picker = page.GetByLabel(Text("選擇專案", "Select project"), new() { Exact = true });
        var editor = page.Locator(".project-editor");
        var displayName = editor.Locator("input");
        var description = editor.Locator("textarea");
        var lifecycle = page.Locator(".lifecycle-inspector .lifecycle-status");
        var feedback = page.Locator(".project-feedback");
        var alert = page.GetByRole(AriaRole.Alert).Filter(new() { HasText = "503" });
        await Expect(picker.Locator("option[value^='project-load-']")).ToHaveCountAsync(500);
        await Expect(picker).ToHaveValueAsync(project);

        try
        {
            await Expect(alert).ToBeVisibleAsync(new() { Timeout = 3_000 });
        }
        catch (PlaywrightException)
        {
            await Expect(feedback).ToContainTextAsync(Text("無法確認專案操作結果", "The result could not be confirmed"));
            await Expect(lifecycle).ToContainTextAsync(Text("使用中", "Active"));
            await feedback.ScrollIntoViewIfNeededAsync();
            await CaptureAsync("read-failure-baseline");
            throw;
        }

        await Expect(alert).Not.ToContainTextAsync("SYNTHETIC-PROJECT-HIERARCHY-DIAGNOSTIC");
        await Expect(displayName).ToHaveValueAsync(string.Empty);
        await Expect(description).ToHaveValueAsync(string.Empty);
        await Expect(lifecycle).Not.ToContainTextAsync(Text("使用中", "Active"));
        await Expect(page.Locator(".project-facts")).Not.ToContainTextAsync(Text("尚未建立", "Not created"));
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = Text("編輯內容", "Edit details"), Exact = true })).ToBeDisabledAsync();
        var retry = alert.GetByRole(AriaRole.Button, new() { Name = Text("重試讀取專案", "Retry project read"), Exact = true });
        await Expect(retry).ToBeFocusedAsync();
        await CaptureAsync("read-failed");

        await page.Keyboard.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(picker).ToHaveValueAsync(project);
        await Expect(displayName).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^LOAD-PROJECT-500"));
        await Expect(description).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^LOAD-PROJECT-DETAIL-500"));
        await Expect(lifecycle).ToContainTextAsync(Text("使用中", "Active"));
        await Expect(page.Locator(".project-facts time")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = Text("工作區背景", "Project background"), Exact = true })).ToBeFocusedAsync();
        await editor.ScrollIntoViewIfNeededAsync();
        await CaptureAsync("readback");

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var file = $"workspace-recovery-{width}-{(english ? "en" : "zh-Hant")}-{(member ? "member" : "admin")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, file) });
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
        }
    }
}
