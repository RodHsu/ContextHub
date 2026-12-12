using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> DateInputViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(DateInputViewports))]
    public async Task Work_item_due_field_shows_the_same_UTC_calendar_date_across_locales(int width, int height, bool english)
    {
        var member = width is 390 or 1024;
        await using var context = await _fixture.CreateContextAsync(new("work-item-date", width, height), "Pacific/Kiritimati");
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, SingleProjectWorkItemLoadUrl, english, member);

        var rows = WorkItemLoadRows(page);
        var search = page.Locator("#work-items-search-input");
        await Expect(rows).ToHaveCountAsync(100);
        await search.FillAsync("LOAD-DETAIL-500");
        await search.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(1);
        await WorkItemLoadRow(page, 500).ClickAsync();
        var editor = page.GetByRole(AriaRole.Region, new() { Name = Text("專案待辦安全編輯", "Secure work item editor") });
        var date = editor.GetByTestId("editor-due-at");
        var mode = editor.GetByTestId("editor-due-mode");
        var save = editor.GetByTestId("editor-save");
        await Expect(editor).ToHaveAttributeAsync("aria-busy", "false");
        await CaptureAsync("confirmed");
        await Expect(date).ToHaveValueAsync("2026/12/11 00:00:00", new() { Timeout = 2_000 });
        await Expect(date).ToBeDisabledAsync();

        await mode.SelectOptionAsync("Set");
        await Expect(date).ToBeEnabledAsync();
        await date.FillAsync("2026/02/30 04:05");
        await date.PressAsync("Tab");
        await Expect(date).ToHaveAttributeAsync("aria-invalid", "true");
        await Expect(date).ToHaveValueAsync("2026/02/30 04:05");
        await Expect(save).ToBeDisabledAsync();
        await CaptureAsync("invalid");

        await date.FillAsync("2026/12/12 04:05");
        await date.PressAsync("Tab");
        await Expect(date).ToHaveValueAsync("2026/12/12 04:05:00");
        await Expect(save).ToBeEnabledAsync();
        var picker = editor.GetByText(Text("選擇日期與時間", "Choose date and time"), new() { Exact = true });
        await picker.PressAsync("Enter");
        var native = editor.GetByLabel(Text("日期選擇器，到期時間 UTC", "Calendar, Due date and time (UTC)"), new() { Exact = true });
        await native.FillAsync("2026-12-13T07:08:09");
        await native.PressAsync("Tab");
        await Expect(date).ToHaveValueAsync("2026/12/13 07:08:09");
        await CaptureAsync("calendar-applied");
        await mode.SelectOptionAsync("Keep");
        await Expect(date).ToHaveValueAsync("2026/12/11 00:00:00");

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene)
        {
            await InteractWithStableLocatorAsync(date, locator => locator.ScrollIntoViewIfNeededAsync());
            await SaveWorkItemLoadScreenshotAsync(page, $"date-input-{width}-{(english ? "en" : "zh-Hant")}-{scene}");
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
        }
    }

    [Fact]
    public async Task Work_item_due_date_uses_a_versioned_save_and_reads_back_the_exact_UTC_instant()
    {
        await using var context = await _fixture.CreateContextAsync(new("work-item-date-save", 390, 844), "Pacific/Kiritimati");
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/project-work-items?checklistEditFixture=date", english: true, member: true);
        await page.GetByText("Checklist editor browser fixture", new() { Exact = true }).First.ClickAsync();
        var editor = page.GetByRole(AriaRole.Region, new() { Name = "Secure work item editor" });
        var date = editor.GetByTestId("editor-due-at");
        var mode = editor.GetByTestId("editor-due-mode");
        var save = editor.GetByTestId("editor-save");
        await mode.SelectOptionAsync("Set");
        await date.FillAsync("2026/12/13 07:08:09.123456");
        await date.PressAsync("Tab");
        await Expect(save).ToBeEnabledAsync();
        await save.PressAsync("Enter");
        await Expect(mode).ToHaveValueAsync("Keep");
        await Expect(date).ToHaveValueAsync("2026/12/13 07:08:09.123456");
        await editor.GetByRole(AriaRole.Button, new() { Name = "Reload for comparison", Exact = true }).ClickAsync();
        var compare = editor.GetByRole(AriaRole.Region, new() { Name = "Work item revision comparison" });
        await Expect(compare.GetByRole(AriaRole.Row).Filter(new() { HasText = "Due date and time (UTC)" }).GetByRole(AriaRole.Cell).Nth(1))
            .ToHaveTextAsync("2026/12/13 07:08:09 UTC");
        await SaveWorkItemLoadScreenshotAsync(page, "date-input-work-item-save-readback-390-en");
    }
}
