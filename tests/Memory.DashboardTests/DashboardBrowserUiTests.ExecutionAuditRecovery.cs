using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> ExecutionAuditRecoveryViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(ExecutionAuditRecoveryViewports))]
    public async Task Execution_audit_503_retries_last_visible_record_and_preserves_the_queue(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("execution-audit-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/agent-executions?domainLoad=executions&executionAuditRecovery=true", english);

        var recent = page.GetByRole(AriaRole.Region, new() { Name = Text("近期執行", "Recent executions"), Exact = true });
        var rows = recent.Locator("tbody tr");
        await Expect(rows).ToHaveCountAsync(25);
        await Expect(rows.Last).ToContainTextAsync("LOAD-EXECUTION-025");
        const string lastExecutionId = "789c0000-0000-0000-0000-000000000025";
        var view = rows.Last.GetByRole(AriaRole.Button, new() { Name = Text($"檢視執行稽核 {lastExecutionId}", $"View execution audit {lastExecutionId}"), Exact = true });
        try
        {
            await Expect(view).ToBeVisibleAsync(new() { Timeout = 3_000 });
        }
        catch
        {
            await CaptureAsync("unnamed-audits-baseline");
            throw;
        }
        var auditNames = await recent.GetByRole(AriaRole.Button).EvaluateAllAsync<string[]>(
            "buttons => buttons.map(button => button.getAttribute('aria-label'))");
        auditNames.Should().HaveCount(25).And.OnlyHaveUniqueItems();
        await view.PressAsync("Enter");

        var error = page.GetByRole(AriaRole.Alert).Filter(new() { HasText = Text("執行", "execution") });
        await Expect(error).ToBeVisibleAsync();
        await error.ScrollIntoViewIfNeededAsync();
        await CaptureAsync("read-failure");
        await Expect(error).ToContainTextAsync("503", new() { Timeout = 2_000 });
        await Expect(error).Not.ToContainTextAsync("SYNTHETIC-EXECUTION-AUDIT-DIAGNOSTIC");
        var retry = error.GetByRole(AriaRole.Button, new() { Name = Text("重試稽核讀取", "Retry audit read"), Exact = true });
        await Expect(retry).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");

        var audit = page.GetByRole(AriaRole.Heading, new() { Name = Text("執行稽核明細", "Execution audit details"), Exact = true });
        await Expect(audit).ToBeFocusedAsync();
        await Expect(page.GetByText(lastExecutionId, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(view).ToHaveAttributeAsync("aria-current", "true");
        await Expect(error).ToHaveCountAsync(0);
        await Expect(rows).ToHaveCountAsync(25);
        await audit.ScrollIntoViewIfNeededAsync();
        await CaptureAsync("selected-readback");

        var project = page.GetByLabel(Text("專案 ID", "Project ID"), new() { Exact = true });
        await project.FillAsync("next-execution-project");
        await Expect(audit).ToHaveCountAsync(0);
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows.First).ToContainTextAsync(Text("請重新整理", "Refresh to load"));
        await project.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(25);
        await Expect(project).ToHaveValueAsync("next-execution-project");
        await Expect(audit).ToHaveCountAsync(0);
        await CaptureAsync("keyboard-project");

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var fileName = $"execution-audit-recovery-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, fileName) });
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
        }
    }
}
