using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    private const string UnevenProjectWorkItemLoadUrl = "/project-work-items?workItemLoad=uneven&workItemPageRecovery=true";

    [Theory]
    [MemberData(nameof(WorkItemPageRecoveryCases))]
    public async Task Work_items_cross_project_500_can_page_recover_and_filter(int width, int height, bool english, bool member)
    {
        await using var context = await _fixture.CreateContextAsync(new("work-items-cross-project-pages", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, UnevenProjectWorkItemLoadUrl, english, member);
        var rows = WorkItemLoadRows(page);
        var next = page.GetByTestId("work-items-next");
        var previous = page.GetByTestId("work-items-previous");
        var pagination = page.GetByRole(AriaRole.Navigation, new() { Name = Text("待辦清單分頁", "Work item pagination"), Exact = true });
        var pageStatus = pagination.GetByRole(AriaRole.Status);
        var alert = page.Locator(".project-work-items-page > [role='alert']").Filter(new() { HasText = "503" });
        var listHeading = page.Locator("#work-items-list-heading");
        var role = member ? "member" : "admin";
        await Expect(rows).ToHaveCountAsync(430);
        await Expect(pageStatus).ToHaveTextAsync(Text("各專案第 1 頁", "Page 1 per project"));
        await Expect(previous).ToBeDisabledAsync();
        var first = await ReadIdsAsync();

        await next.PressAsync("Enter");
        await Expect(alert).ToBeVisibleAsync();
        await Expect(alert).Not.ToContainTextAsync("SYNTHETIC-WORK-ITEM-PAGE-DIAGNOSTIC");
        await Expect(rows).ToHaveCountAsync(430);
        (await ReadIdsAsync()).Should().Equal(first);
        await Expect(pageStatus).ToHaveTextAsync(Text("各專案第 1 頁", "Page 1 per project"));
        var retry = alert.GetByRole(AriaRole.Button, new() { Name = Text("重試讀取這一頁", "Retry this page"), Exact = true });
        await Expect(retry).ToBeFocusedAsync();
        await RecordInventoryLoadAsync(page, $"work-items-cross-{role}", width, english, 430, "first-page-retained");

        await page.Keyboard.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(rows).ToHaveCountAsync(70);
        await Expect(pageStatus).ToHaveTextAsync(Text("各專案第 2 頁", "Page 2 per project"));
        await Expect(listHeading).ToBeFocusedAsync();
        await Expect(next).ToBeDisabledAsync();
        var all = first.Concat(await ReadIdsAsync()).ToArray();
        all.Distinct(StringComparer.Ordinal).Should().HaveCount(500);
        all.Should().BeEquivalentTo(Enumerable.Range(1, 500).Select(index => $"work-item-select-78500000000000000000{index:000000000000}"));
        await RecordInventoryLoadAsync(page, $"work-items-cross-{role}", width, english, 70, "second-page-readback");

        var region = page.GetByTestId("work-items-list-scroll");
        await region.FocusAsync();
        await region.PressAsync("Control+End");
        var last = WorkItemLoadRow(page, 500);
        await Expect(last).ToBeInViewportAsync();
        await last.PressAsync("Enter");
        await ExpectWorkItemLoadLastDetailAsync(page);
        await Expect(last).ToHaveAttributeAsync("aria-current", "true");
        await RecordInventoryLoadAsync(page, $"work-items-cross-{role}", width, english, 70, "record-500-detail");
        var back = page.GetByTestId("work-items-back");
        if (await back.IsVisibleAsync())
        {
            await back.PressAsync("Enter");
            await Expect(last).ToBeFocusedAsync();
        }
        await Expect(listHeading).ToBeVisibleAsync();

        await previous.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(430);
        (await ReadIdsAsync()).Should().Equal(first);
        var search = page.Locator("#work-items-search-input");
        await search.FillAsync("跨專案末筆 end-of-project");
        await search.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(2);
        await Expect(WorkItemLoadRow(page, 150)).ToContainTextAsync("dashboard-test");
        await Expect(last).ToContainTextAsync("Vital_AirMeet_Document");

        var filters = page.GetByTestId("work-items-filter-toggle");
        if (await filters.IsVisibleAsync())
        {
            await filters.PressAsync("Enter");
            await Expect(filters).ToHaveAttributeAsync("aria-expanded", "true");
        }
        var maturity = page.GetByLabel(Text("篩選成熟度", "Filter by maturity"));
        var execution = page.GetByLabel(Text("篩選待辦狀態", "Filter by work item status"));
        await maturity.SelectOptionAsync("InDevelopment");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(last).ToBeVisibleAsync();
        await execution.SelectOptionAsync("InProgress");
        await Expect(rows).ToHaveCountAsync(0);
        await execution.SelectOptionAsync("Pending");
        await Expect(last).ToBeVisibleAsync();
        await Expect(rows).ToHaveCountAsync(1);
        await RecordInventoryLoadAsync(page, $"work-items-cross-{role}", width, english, 1, "combined-search-and-filters");

        Task<string[]> ReadIdsAsync() => rows.EvaluateAllAsync<string[]>("items => items.map(item => item.dataset.testid)");
        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(false, 390, 844)]
    [InlineData(true, 1440, 900)]
    public async Task Work_items_cross_project_denial_clears_both_pages_and_the_open_detail(bool member, int width, int height)
    {
        await using var context = await _fixture.CreateContextAsync(new("work-items-cross-project-denial", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, UnevenProjectWorkItemLoadUrl + "&workItemPageDenied=true", english: member, member);
        await Expect(WorkItemLoadRows(page)).ToHaveCountAsync(430);
        await WorkItemLoadRow(page, 250).PressAsync("Enter");
        var title = page.GetByTestId("editor-title");
        await Expect(title).ToBeVisibleAsync();
        await Expect(title).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^LOAD-250"));
        var back = page.GetByTestId("work-items-back");
        if (await back.IsVisibleAsync()) await back.PressAsync("Enter");
        await page.GetByTestId("work-items-next").PressAsync("Enter");
        var alert = page.Locator(".project-work-items-page > [role='alert']").Filter(new() { HasText = "403" });
        await Expect(alert).ToBeVisibleAsync();
        await Expect(WorkItemLoadRows(page)).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("editor-title")).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("work-items-next")).ToHaveCountAsync(0);
        await Expect(alert.GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
        var role = member ? "member" : "admin";
        await RecordInventoryLoadAsync(page, $"work-items-cross-{role}", width, member, 0, "denial-cleared");

        await page.GetByTestId("work-items-refresh").PressAsync("Enter");
        await Expect(WorkItemLoadRows(page)).ToHaveCountAsync(430);
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(WorkItemLoadRow(page, 500)).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("work-items-previous")).ToBeDisabledAsync();
        await Expect(WorkItemLoadRow(page, 1)).ToHaveAttributeAsync("aria-current", "true");
        await Expect(WorkItemLoadRow(page, 250)).Not.ToHaveAttributeAsync("aria-current", "true");
        await RecordInventoryLoadAsync(page, $"work-items-cross-{role}", width, member, 430, "authorized-list-reloaded");
    }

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
