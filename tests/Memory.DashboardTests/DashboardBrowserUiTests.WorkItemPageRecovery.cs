using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Fact]
    public async Task Work_item_page_denial_clears_the_selected_detail_and_pagination()
    {
        await using var context = await _fixture.CreateContextAsync(new("work-item-page-denial", 390, 844));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, SingleProjectWorkItemLoadUrl + "&workItemPageRecovery=true&workItemPageDenied=true", english: true, member: true);
        var next = page.GetByTestId("work-items-next");
        for (var index = 101; index <= 301; index += 100)
        {
            await next.ClickAsync();
            await Expect(WorkItemLoadRow(page, index)).ToBeVisibleAsync();
        }

        await next.ClickAsync();
        var alert = page.Locator(".project-work-items-page > [role='alert']").Filter(new() { HasText = "403" });
        await Expect(alert).ToBeVisibleAsync();
        await Expect(WorkItemLoadRows(page)).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("editor-title")).ToHaveCountAsync(0);
        await Expect(next).ToHaveCountAsync(0);
        await Expect(alert.GetByRole(AriaRole.Button, new() { Name = "Retry this page", Exact = true })).ToHaveCountAsync(0);
    }

    public static IEnumerable<object[]> WorkItemPageRecoveryCases =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        from member in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english, member };

    [Theory]
    [MemberData(nameof(WorkItemPageRecoveryCases))]
    public async Task Work_item_page_503_retries_the_failed_offset_without_discarding_the_draft(int width, int height, bool english, bool member)
    {
        const string draftTitle = "本次草稿 / unsaved draft";
        await using var context = await _fixture.CreateContextAsync(new("work-item-page-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, SingleProjectWorkItemLoadUrl + "&workItemPageRecovery=true", english, member);
        var next = page.GetByTestId("work-items-next");
        for (var index = 101; index <= 301; index += 100)
        {
            await next.ClickAsync();
            await Expect(WorkItemLoadRow(page, index)).ToBeVisibleAsync();
        }

        await WorkItemLoadRow(page, 301).PressAsync("Enter");
        var title = page.GetByTestId("editor-title");
        await Expect(title).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^LOAD-301"));
        await title.FillAsync(draftTitle);
        await title.PressAsync("Tab");
        var back = page.GetByTestId("work-items-back");
        if (await back.IsVisibleAsync()) await back.ClickAsync();

        await Expect(next).ToBeEnabledAsync();
        await next.ClickAsync();
        var list = page.Locator("#work-items-list");
        var alert = page.Locator(".project-work-items-page > [role='alert']").Filter(new() { HasText = "503" });
        try
        {
            await Expect(alert).ToBeVisibleAsync(new() { Timeout = 3_000 });
        }
        catch (PlaywrightException)
        {
            await Expect(page.Locator(".project-work-items-page > .inline-error")).ToContainTextAsync(Text("無法載入目前範圍的待辦", "Could not load the selected work items"));
            await CaptureAsync("failure-baseline");
            throw;
        }

        await Expect(alert).Not.ToContainTextAsync("SYNTHETIC-WORK-ITEM-PAGE-DIAGNOSTIC");
        await Expect(WorkItemLoadRow(page, 301)).ToBeVisibleAsync();
        await Expect(WorkItemLoadRow(page, 500)).ToHaveCountAsync(0);
        var retry = alert.GetByRole(AriaRole.Button, new() { Name = Text("重試讀取這一頁", "Retry this page"), Exact = true });
        await Expect(retry).ToBeFocusedAsync();
        (await alert.EvaluateAsync<bool>("element => element.closest('.project-work-items-page').querySelector('.project-work-items-workspace').getBoundingClientRect().top >= element.getBoundingClientRect().bottom - 1")).Should().BeTrue();
        await CaptureAsync("failure");

        if (english) await retry.ClickAsync();
        else await page.Keyboard.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(WorkItemLoadRow(page, 500)).ToBeVisibleAsync();
        await Expect(WorkItemLoadRow(page, 301)).ToHaveCountAsync(0);
        await Expect(list.GetByRole(AriaRole.Heading, new() { Name = Text("相關待辦", "Work items"), Exact = true })).ToBeFocusedAsync();
        await Expect(title).ToHaveValueAsync(draftTitle);
        await Expect(next).ToBeDisabledAsync();
        await CaptureAsync("readback");
        await WorkItemLoadRow(page, 500).PressAsync("Enter");
        await ExpectWorkItemLoadLastDetailAsync(page);

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var file = $"work-items-page-{width}-{(english ? "en" : "zh-Hant")}-{(member ? "member" : "admin")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, file) });
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
        }
    }
}
