using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> PreferenceRecoveryViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(PreferenceRecoveryViewports))]
    public async Task Preferences_500_keep_draft_and_confirm_mutations_during_read_failures(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("preference-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/preferences?domainLoad=preferences&preferenceRecovery=true", english, member: !english);
        var pagination = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "Preference pagination" : "偏好分頁" });
        var row = page.Locator(".preferences-list-scroll-shell article.stack-item").Last;
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh preferences" : "重新整理偏好", Exact = true });
        var alerts = page.GetByRole(AriaRole.Alert);
        var receipt = page.Locator(".preferences-receipt");
        await Expect(pagination).ToContainTextAsync("500");
        await pagination.GetByRole(AriaRole.Button, new() { Name = english ? "Last page" : "最後一頁" }).PressAsync("Enter");
        await Expect(row).ToContainTextAsync("LOAD-PREFERENCE-500");
        var edit = row.GetByRole(AriaRole.Button, new() { Name = english ? "Edit" : "編輯" });
        var editor = page.GetByRole(AriaRole.Heading, new() { Name = english ? "Edit preference" : "偏好編輯", Exact = true });
        var editorState = page.Locator(".preference-editor-meta[role=status]");
        await edit.PressAsync("Enter");
        try
        {
            await Expect(editor).ToBeFocusedAsync(new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-editor-offscreen");
            throw;
        }
        var editorOnTop = await editor.EvaluateAsync<bool>("""
            element => {
                const box = element.getBoundingClientRect();
                return box.top >= 0 && box.bottom <= innerHeight
                    && element.contains(document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2));
            }
            """);
        editorOnTop.Should().BeTrue();
        await Expect(edit).ToHaveAccessibleNameAsync(english ? "Edit preference-load-500" : "編輯 preference-load-500");
        await Expect(edit).ToHaveAttributeAsync("aria-current", "true");
        await Expect(page.GetByRole(AriaRole.Group, new() { Name = english ? "Filter preferences by category" : "偏好類別篩選" })).ToBeVisibleAsync();
        await Expect(editorState).ToContainTextAsync("preference-load-500");
        await Expect(page.Locator(".toast")).ToHaveCountAsync(0);
        await CaptureAsync("editor-focused");
        await page.Keyboard.PressAsync("Tab");
        var key = page.GetByLabel(english ? "Key" : "鍵值 (Key)", new() { Exact = true });
        await Expect(key).ToBeFocusedAsync();
        await Expect(key).ToHaveValueAsync("preference-load-500");
        var content = page.GetByLabel(english ? "Content" : "內容 (Content)", new() { Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Save preference" : "儲存偏好", Exact = true });
        const string draft = "Preference recovery 草稿 draft with a long value 長內容 and a preserved identifier EN-2026.";
        await content.FillAsync(draft);
        await save.PressAsync("Enter");
        try
        {
            await Expect(alerts.Filter(new() { HasText = english ? "Could not confirm that the preference was saved" : "無法確認偏好是否已儲存" })).ToBeVisibleAsync(new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-save-failure");
            throw;
        }
        await Expect(content).ToHaveValueAsync(draft);
        await Expect(save).ToBeDisabledAsync();
        await refresh.PressAsync("Enter");
        await Expect(content).ToHaveValueAsync(draft);
        await save.PressAsync("Enter");
        await Expect(receipt).ToContainTextAsync(english ? "Preference saved" : "偏好已儲存");
        await Expect(alerts.Filter(new() { HasText = english ? "Could not refresh preferences" : "無法更新偏好清單" })).ToBeVisibleAsync();
        await Expect(row).ToContainTextAsync(draft);
        await CaptureAsync("confirmed-with-list-error");
        await refresh.PressAsync("Enter");
        await Expect(alerts).ToHaveCountAsync(0);
        await Expect(pagination).ToContainTextAsync("50");
        await Expect(row).ToContainTextAsync("LOAD-PREFERENCE-500");
        await Expect(row).ToContainTextAsync(draft);

        var archive = row.GetByRole(AriaRole.Button, new() { Name = english ? "Archive preference-load-500" : "封存 preference-load-500", Exact = true });
        await archive.PressAsync("Enter");
        await Expect(alerts.Filter(new() { HasText = english ? "Could not confirm the preference status change" : "無法確認偏好狀態是否已更新" })).ToBeVisibleAsync();
        await Expect(archive).ToBeDisabledAsync();
        await refresh.PressAsync("Enter");
        await Expect(alerts.Filter(new() { HasText = english ? "Could not refresh preferences" : "無法更新偏好清單" })).ToBeVisibleAsync();
        await Expect(archive).ToBeDisabledAsync();
        await CaptureAsync("archive-uncertain");
        await refresh.PressAsync("Enter");
        await row.GetByRole(AriaRole.Button, new() { Name = english ? "Restore preference-load-500" : "還原 preference-load-500", Exact = true }).PressAsync("Enter");
        await Expect(receipt).ToContainTextAsync(english ? "Preference restored" : "偏好已還原");
        await refresh.PressAsync("Enter");
        await Expect(alerts).ToHaveCountAsync(0);
        await Expect(archive).ToBeVisibleAsync();
        await Expect(row).ToContainTextAsync(draft);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);
        await CaptureAsync("restored");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "New preference" : "建立新偏好", Exact = true }).PressAsync("Enter");
        await Expect(editor).ToBeFocusedAsync();
        await Expect(key).ToBeEmptyAsync();
        await Expect(editorState).ToHaveTextAsync(english ? "Create a new preference." : "建立新的使用者偏好項目。");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"preferences-recovery-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
