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
    [InlineData(375, 800, false)]
    [InlineData(375, 800, true)]
    public async Task Preferences_500_catalog_separates_unavailable_empty_and_filtered_lists(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("preferences-catalog", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/preferences?domainLoad=preferences&preferenceCatalogRecovery=true", english, member: !english);
        var list = page.Locator(".preferences-list-panel");
        var filters = list.GetByRole(AriaRole.Group, new() { Name = english ? "Filter preferences by category" : "偏好類別篩選", Exact = true });
        var all = filters.GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex(english ? "^All " : "^全部 ") });
        var category = filters.GetByRole(AriaRole.Button, new() { Name = english ? "Engineering principle (0)" : "工程原則 (0)", Exact = true });
        var pager = list.GetByRole(AriaRole.Navigation, new() { Name = english ? "Preference pagination" : "偏好分頁", Exact = true });
        var empty = list.GetByRole(AriaRole.Status).Filter(new() { HasText = english ? "No saved preferences yet" : "尚未儲存偏好" });
        var filteredEmpty = list.GetByRole(AriaRole.Status).Filter(new() { HasText = english ? "No preferences match this category" : "此類別沒有符合的偏好" });
        var rows = list.Locator(".preferences-list-scroll-shell article");
        var alert = page.GetByRole(AriaRole.Alert);
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh preferences" : "重新整理偏好", Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Save preference" : "儲存偏好", Exact = true });
        var key = page.GetByLabel(english ? "Key" : "鍵值", new() { Exact = true });

        await Expect(alert).ToContainTextAsync(english ? "Could not load preferences" : "無法載入偏好清單");
        try
        {
            await Expect(pager).ToHaveCountAsync(0, new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-false-zero");
            throw;
        }
        await Expect(all).ToHaveTextAsync(english ? "All (—)" : "全部 (—)");
        await Expect(all).ToBeDisabledAsync();
        await Expect(empty).ToHaveCountAsync(0);
        await Expect(save).ToBeDisabledAsync();
        await refresh.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(empty).ToBeVisibleAsync();
        await Expect(all).ToHaveTextAsync(english ? "All (0)" : "全部 (0)");
        await Expect(pager).ToHaveCountAsync(0);
        await Expect(save).ToBeEnabledAsync();
        await CaptureAsync("confirmed-empty");
        const string draftKey = "draft-preference-catalog";
        await key.FillAsync(draftKey);

        await refresh.PressAsync("Enter");
        await Expect(alert).ToBeVisibleAsync();
        await Expect(empty).ToHaveCountAsync(0);
        await Expect(all).ToHaveTextAsync(english ? "All (—)" : "全部 (—)");
        await Expect(key).ToHaveValueAsync(draftKey);
        await refresh.PressAsync("Enter");
        await Expect(all).ToHaveTextAsync(english ? "All (500)" : "全部 (500)");
        await category.PressAsync("Enter");
        await Expect(filteredEmpty).ToBeVisibleAsync();
        await Expect(pager).ToHaveCountAsync(0);
        await Expect(list.Locator(".preferences-list-scroll-shell")).ToHaveCountAsync(0);
        await Expect(key).ToHaveValueAsync(draftKey);
        var gap = await list.EvaluateAsync<double>("""
            panel => panel.querySelector('.preference-filter-strip').getBoundingClientRect().top
                - panel.querySelector('[role=status].empty-inline').getBoundingClientRect().bottom
            """);
        gap.Should().BeGreaterThanOrEqualTo(8);
        await CaptureAsync("category-empty");
        await all.PressAsync("Enter");
        await pager.GetByRole(AriaRole.Button, new() { Name = english ? "Last page" : "最後一頁", Exact = true }).PressAsync("Enter");
        await rows.Last.GetByRole(AriaRole.Button, new() { Name = english ? "Edit preference-load-500" : "編輯 preference-load-500", Exact = true }).PressAsync("Enter");
        await Expect(key).ToHaveValueAsync("preference-load-500");

        await refresh.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync(english ? "Preferences are unavailable" : "無法存取偏好清單");
        await Expect(all).ToHaveTextAsync(english ? "All (—)" : "全部 (—)");
        await Expect(pager).ToHaveCountAsync(0);
        await Expect(rows).ToHaveCountAsync(0);
        await Expect(key).ToHaveValueAsync(string.Empty);
        await Expect(save).ToBeDisabledAsync();
        await CaptureAsync("access-denied");
        await refresh.PressAsync("Enter");
        await Expect(all).ToHaveTextAsync(english ? "All (500)" : "全部 (500)");
        await Expect(key).ToHaveValueAsync("preference-load-001");
        var widths = await page.Locator("html, main").EvaluateAllAsync<int[]>("elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        widths.Should().OnlyContain(value => value >= 0 && value <= 1);

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await list.Locator(".panel-title").ScrollIntoViewIfNeededAsync();
            var filename = $"preferences-catalog-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, filename) });
        }
    }

    [Theory]
    [MemberData(nameof(PreferenceRecoveryViewports))]
    [InlineData(375, 800, false)]
    [InlineData(375, 800, true)]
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
        var key = page.GetByLabel(english ? "Key" : "鍵值", new() { Exact = true });
        await Expect(key).ToBeFocusedAsync();
        await Expect(key).ToHaveValueAsync("preference-load-500");
        var content = page.GetByLabel(english ? "Content" : "內容", new() { Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Save preference" : "儲存偏好", Exact = true });
        const string draft = "Preference recovery 草稿 draft with a long value 長內容 and a preserved identifier EN-2026.";
        await content.FillAsync(draft);
        await Expect(save).ToBeEnabledAsync();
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
        await Expect(save).ToBeEnabledAsync();
        await save.PressAsync("Enter");
        await Expect(receipt).ToContainTextAsync(english ? "Preference saved" : "偏好已儲存");
        await Expect(save).ToBeEnabledAsync();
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
