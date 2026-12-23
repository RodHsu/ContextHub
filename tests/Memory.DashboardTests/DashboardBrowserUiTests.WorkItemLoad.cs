using System.Text.Json;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    private const string SingleProjectWorkItemLoadUrl = "/project-work-items?workItemLoad=single";
    private const string MultiProjectWorkItemLoadUrl = "/project-work-items?workItemLoad=multi";

    public static IEnumerable<object[]> WorkItemMaturityCases =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        from member in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english, member };

    [Theory]
    [MemberData(nameof(WorkItemMaturityCases))]
    public async Task Work_item_definition_maturity_is_independently_editable_and_filterable(int width, int height, bool english, bool member)
    {
        await using var context = await _fixture.CreateContextAsync(new("work-item-independent-maturity", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/project-work-items?checklistEditFixture=maturity", english, member);
        var maturityLabel = english ? "Maturity" : "成熟度";
        string[] maturityOptions = english
            ? ["Discussing", "Draft", "Ready for development", "In development", "Frozen", "Superseded"]
            : ["討論中", "草稿", "可開發", "開發中", "已凍結", "已取代"];

        var compose = page.Locator(".project-work-item-compose");
        await page.GetByTestId("work-items-compose").PressAsync("Enter");
        await Expect(compose.GetByText(maturityLabel, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(compose.GetByLabel(english ? "Choose maturity" : "選擇成熟度", new() { Exact = true }).Locator("option"))
            .ToHaveTextAsync(maturityOptions);
        await compose.GetByRole(AriaRole.Button, new() { Name = english ? "Cancel" : "取消", Exact = true }).PressAsync("Enter");
        await Expect(compose).ToHaveCountAsync(0);

        var row = page.GetByTestId("work-item-select-a9486ac7a2774f8cbe3d7c9bceff1bd3");
        await row.PressAsync("Enter");
        var maturity = page.GetByRole(AriaRole.Combobox, new() { Name = maturityLabel, Exact = true })
            .And(page.GetByTestId("editor-definition"));
        await Expect(maturity).ToBeEnabledAsync();
        await Expect(maturity).ToHaveValueAsync("ReadyForDevelopment");
        await Expect(maturity.Locator("option")).ToHaveTextAsync(maturityOptions);
        await CaptureAsync("original");
        await Expect(maturity.Locator("option[value=InDevelopment]")).ToHaveTextAsync(english ? "In development" : "開發中");
        var executionLabel = english ? "In progress" : "進行中";
        await Expect(row.Locator(".status-badge").First).ToHaveTextAsync(executionLabel);
        await Expect(row.Locator(".status-badge").Last).ToHaveTextAsync(english ? "Ready for development" : "可開發");
        await maturity.SelectOptionAsync("InDevelopment");
        var save = page.GetByTestId("editor-save");
        await Expect(save).ToBeEnabledAsync();
        await save.PressAsync("Enter");
        await Expect(page.GetByTestId("editor-original-revision")).ToHaveTextAsync(english ? "Original revision: 2" : "原讀取版本：2");
        await Expect(row.Locator(".status-badge").First).ToHaveTextAsync(executionLabel);
        await Expect(row.Locator(".status-badge").Last).ToHaveTextAsync(english ? "In development" : "開發中");
        await CaptureAsync("saved");

        var back = page.GetByTestId("work-items-back");
        if (await back.IsVisibleAsync()) await back.PressAsync("Enter");
        await Expect(page.Locator("#work-items-list-heading")).ToBeVisibleAsync();
        var filterToggle = page.GetByTestId("work-items-filter-toggle");
        if (await filterToggle.IsVisibleAsync() && await filterToggle.GetAttributeAsync("aria-expanded") == "false")
        {
            await filterToggle.PressAsync("Enter");
            await Expect(filterToggle).ToHaveAttributeAsync("aria-expanded", "true");
        }
        var maturityFilter = page.GetByLabel(english ? "Filter by maturity" : "篩選成熟度", new() { Exact = true });
        var executionFilter = page.GetByLabel(english ? "Filter by work item status" : "篩選待辦狀態", new() { Exact = true });
        await Expect(maturityFilter.Locator("option")).ToHaveTextAsync(
            [english ? "All maturity levels" : "所有成熟度", .. maturityOptions]);
        await maturityFilter.SelectOptionAsync("InDevelopment");
        await executionFilter.SelectOptionAsync("Pending");
        await Expect(row).ToHaveCountAsync(0);
        await executionFilter.SelectOptionAsync("InProgress");
        await Expect(row).ToHaveCountAsync(1);
        await row.PressAsync("Enter");
        await Expect(maturity).ToHaveValueAsync("InDevelopment");
        await Expect(page.GetByTestId("editor-original-revision")).ToHaveTextAsync(english ? "Original revision: 2" : "原讀取版本：2");
        var compare = page.GetByTestId("editor-compare");
        await Expect(compare).ToBeEnabledAsync();
        await compare.PressAsync("Enter");
        var comparison = page.GetByTestId("editor-comparison");
        var latestMaturity = comparison.Locator("tbody tr").Filter(new() { HasText = maturityLabel }).Locator("td").Nth(1);
        await Expect(latestMaturity).ToHaveTextAsync(maturityOptions[3]);
        var latestRevision = comparison.Locator("tbody tr").Filter(new() { Has = page.GetByTestId("comparison-base-revision") }).Locator("td").Nth(1);
        await Expect(latestRevision).ToHaveTextAsync("2");
        await CaptureAsync("readback");

        async Task CaptureAsync(string scene)
        {
            var file = $"work-item-independent-maturity-{width}-{(english ? "en" : "zh-Hant")}-{(member ? "member" : "admin")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, file) });
            var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
            overflow.Should().BeInRange(0, 1);
        }
    }

    [Theory]
    [InlineData(320, 700)]
    [InlineData(375, 800)]
    [InlineData(390, 844)]
    [InlineData(768, 1024)]
    [InlineData(1024, 768)]
    [InlineData(1440, 900)]
    public async Task Work_items_500_records_should_fit_the_list_and_detail_in_both_languages(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport($"work-items-load-{width}", width, height));
        var page = await context.NewPageAsync();

        // Use the actual Testing dashboard authentication and UI with the synthetic
        // API double; this test makes no persistence or Production acceptance claim.
        if (width == 375)
        {
            await LoginAndOpenAsync(page, "/account/authentication");
            await page.GotoAsync(new Uri(_fixture.BaseUri, SingleProjectWorkItemLoadUrl).ToString());
        }
        else
        {
            await LoginAndOpenAsync(page, SingleProjectWorkItemLoadUrl);
        }

        var evidence = new List<WorkItemLoadGeometry>();
        await CheckLayoutAsync("zh-Hant");

        await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await page.GotoAsync(new Uri(_fixture.BaseUri, SingleProjectWorkItemLoadUrl).ToString());
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await CheckLayoutAsync("en");

        await page.ReloadAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Project work items", Exact = true })).ToBeVisibleAsync();
        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        await File.WriteAllTextAsync(Path.Combine(_fixture.ArtifactDirectory, $"work-items-load-{width}-geometry.json"),
            JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));

        async Task CheckLayoutAsync(string language)
        {
            var alreadyOpenBack = page.GetByTestId("work-items-back");
            if (await alreadyOpenBack.IsVisibleAsync())
                await alreadyOpenBack.ClickAsync();

            var rows = WorkItemLoadRows(page);
            await Expect(rows).ToHaveCountAsync(100);
            await Expect(WorkItemLoadRow(page, 1)).ToBeVisibleAsync();
            evidence.Add(await AssertWorkItemLoadGeometryAsync(page, language, "list", width));
            await SaveWorkItemLoadScreenshotAsync(page, $"work-items-load-{width}-{language}-list");

            var search = page.Locator("#work-items-search-input");
            await search.FillAsync("LOAD-DETAIL-500");
            await search.PressAsync("Enter");
            await Expect(rows).ToHaveCountAsync(1);
            await WorkItemLoadRow(page, 500).ClickAsync();
            await ExpectWorkItemLoadLastDetailAsync(page);
            if (language == "en")
            {
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Secure work item editor" });
                await Expect(editor.GetByLabel("Description", new() { Exact = true })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Reload for comparison" }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Columnheader, new() { Name = "Current draft" })).ToBeVisibleAsync();
                var comparison = editor.GetByRole(AriaRole.Region, new() { Name = "Work item revision comparison" });
                await Expect(comparison.GetByRole(AriaRole.Row).Filter(new() { HasText = "Due date and time (UTC)" }).GetByRole(AriaRole.Cell).Last)
                    .ToHaveTextAsync("2026/12/11 00:00:00 UTC");
                await Expect(comparison.GetByRole(AriaRole.Row).Filter(new() { HasText = "Definition maturity" }).GetByRole(AriaRole.Cell).Last)
                    .ToHaveTextAsync("In development");
            }
            evidence.Add(await AssertWorkItemLoadGeometryAsync(page, language, "detail", width));
            await SaveWorkItemLoadScreenshotAsync(page, $"work-items-load-{width}-{language}-detail");

            var back = page.GetByTestId("work-items-back");
            if (await back.IsVisibleAsync())
                await back.ClickAsync();
            await Expect(search).ToBeVisibleAsync();
            await Expect(search).ToHaveValueAsync("LOAD-DETAIL-500");
            await Expect(WorkItemLoadRow(page, 500)).ToBeVisibleAsync();

            await search.FillAsync(string.Empty);
            await search.PressAsync("Enter");
            await Expect(rows).ToHaveCountAsync(100);
            await Expect(WorkItemLoadRow(page, 1)).ToBeVisibleAsync();

            var toggle = page.GetByTestId("work-items-filter-toggle");
            if (await toggle.IsVisibleAsync() && await toggle.GetAttributeAsync("aria-expanded") == "false")
                await toggle.ClickAsync();
            var filter = page.GetByLabel(language == "en" ? "Filter by work item status" : "篩選待辦狀態");
            await filter.SelectOptionAsync("Pending");
            await Expect(WorkItemLoadRow(page, 1)).ToHaveCountAsync(0);
            await Expect(WorkItemLoadRow(page, 2)).ToBeVisibleAsync();
            await Expect(WorkItemLoadRow(page, 200)).ToHaveCountAsync(1);
            await filter.SelectOptionAsync(string.Empty);
            await Expect(WorkItemLoadRow(page, 1)).ToBeVisibleAsync();
        }
    }

    [Fact]
    public async Task Work_items_500_records_should_page_through_all_five_pages_and_reach_the_last_detail()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("work-items-pagination-500", 1440, 900));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, SingleProjectWorkItemLoadUrl);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var pageIndex = 0; pageIndex < 5; pageIndex++)
        {
            await Expect(WorkItemLoadRow(page, pageIndex * 100 + 1)).ToBeVisibleAsync();
            await Expect(WorkItemLoadRows(page)).ToHaveCountAsync(100);
            var identifiers = await WorkItemLoadRows(page).EvaluateAllAsync<string[]>("rows => rows.map(row => row.dataset.testid)");
            foreach (var identifier in identifiers)
                seen.Add(identifier).Should().BeTrue("each result should appear once across pages");

            if (pageIndex < 4)
                await page.GetByTestId("work-items-next").ClickAsync();
        }

        seen.Should().HaveCount(500);
        await Expect(page.GetByTestId("work-items-next")).ToBeDisabledAsync();
        await WorkItemLoadRow(page, 500).ClickAsync();
        await ExpectWorkItemLoadLastDetailAsync(page);
        await page.GetByTestId("work-items-previous").ClickAsync();
        await Expect(WorkItemLoadRow(page, 301)).ToBeVisibleAsync();
        await Expect(page.GetByTestId("work-item-retained-selection")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Work_items_500_across_projects_should_keep_a_bounded_scrollable_list()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("work-items-all-projects-500", 320, 700));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, MultiProjectWorkItemLoadUrl);

        // Current all-project mode returns up to 100 rows from each accessible project.
        // This case intentionally has 500 DOM rows to exercise the fixed-height list.
        await Expect(WorkItemLoadRows(page)).ToHaveCountAsync(500);
        var rows = WorkItemLoadRows(page);
        var ids = await rows.EvaluateAllAsync<string[]>("items => items.map(item => item.dataset.testid)");
        ids.Distinct(StringComparer.Ordinal).Should().HaveCount(500);
        var geometry = await AssertWorkItemLoadGeometryAsync(page, "zh-Hant", "list-500", 320);
        ((double)geometry.ListScrollHeight).Should().BeGreaterThan(geometry.ListHeight);
        await WorkItemLoadRow(page, 500).PressAsync("Enter");
        await ExpectWorkItemLoadLastDetailAsync(page);
        await page.GetByTestId("work-items-back").PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(500);
        await Expect(WorkItemLoadRow(page, 500)).ToBeFocusedAsync();
    }

    [Fact]
    public async Task Work_items_500_should_filter_both_maturities_before_pagination_and_reset_detail_scroll()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("work-items-maturity-500", 1440, 900));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, SingleProjectWorkItemLoadUrl);
        var maturity = page.GetByLabel("篩選成熟度");
        await maturity.SelectOptionAsync("ReadyForDevelopment");
        await Expect(WorkItemLoadRow(page, 202)).ToBeVisibleAsync();
        await Expect(WorkItemLoadRow(page, 1)).ToHaveCountAsync(0);
        await Expect(WorkItemLoadRows(page)).ToHaveCountAsync(100);
        await page.GetByTestId("work-items-next").ClickAsync();
        await Expect(WorkItemLoadRow(page, 402)).ToBeVisibleAsync();
        await Expect(WorkItemLoadRows(page)).ToHaveCountAsync(50);
        await Expect(WorkItemLoadRow(page, 499)).ToHaveCountAsync(1);
        await maturity.SelectOptionAsync("InDevelopment");
        await Expect(WorkItemLoadRow(page, 1)).ToBeVisibleAsync();
        await Expect(WorkItemLoadRow(page, 202)).ToHaveCountAsync(0);
        var status = page.GetByLabel("篩選待辦狀態");
        await status.SelectOptionAsync("Pending");
        await Expect(WorkItemLoadRows(page)).ToHaveCountAsync(1);
        await Expect(WorkItemLoadRow(page, 500)).ToHaveCountAsync(1);
        await status.SelectOptionAsync(string.Empty);

        await WorkItemLoadRow(page, 1).ClickAsync();
        var detail = page.GetByTestId("work-items-detail-scroll");
        await Expect(page.GetByTestId("editor-title")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^LOAD-001"));
        var scrolled = await detail.EvaluateAsync<int>("element => { element.scrollTop = element.scrollHeight; return element.scrollTop; }");
        scrolled.Should().BeGreaterThan(0);
        await WorkItemLoadRow(page, 3).ClickAsync();
        await Expect(page.GetByTestId("editor-title")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^LOAD-003"));
        (await detail.EvaluateAsync<int>("element => element.scrollTop")).Should().Be(0);
    }

    private static async Task ExpectWorkItemLoadLastDetailAsync(IPage page)
    {
        await Expect(page.GetByTestId("editor-title")).ToHaveValueAsync($"LOAD-500 工作項目 / Work item {new string('W', 128)}");
        (await page.GetByTestId("editor-description").InputValueAsync()).Should().StartWith("LOAD-DETAIL-500");
    }

    private static ILocator WorkItemLoadRows(IPage page) => page.Locator("[data-testid^='work-item-select-']");

    private static ILocator WorkItemLoadRow(IPage page, int index) =>
        page.GetByTestId($"work-item-select-78500000000000000000{index:000000000000}");

    private async Task SaveWorkItemLoadScreenshotAsync(IPage page, string name)
    {
        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"{name}.png") });
    }

    private static async Task<WorkItemLoadGeometry> AssertWorkItemLoadGeometryAsync(IPage page, string language, string state, int width)
    {
        var values = await page.EvaluateAsync<double[]>(
            """
            () => {
                const measure = element => element?.getBoundingClientRect().height ?? 0;
                const html = document.documentElement;
                const content = document.querySelector('main.content');
                const list = document.querySelector('[data-testid="work-items-list-scroll"]');
                const detail = document.querySelector('[data-testid="work-items-detail-scroll"]');
                const workspace = document.querySelector('[data-testid="work-items-workspace"]');
                return [innerWidth, innerHeight, html.scrollWidth - html.clientWidth,
                    content ? content.scrollWidth - content.clientWidth : -1,
                    measure(list), list?.scrollHeight ?? 0, measure(detail), measure(workspace)];
            }
            """);
        var geometry = new WorkItemLoadGeometry(language, state, (int)values[0], (int)values[1],
            (int)values[2], (int)values[3], values[4], (int)values[5], values[6], values[7]);
        geometry.Width.Should().Be(width);
        geometry.DocumentOverflow.Should().BeInRange(0, 1, "the dashboard document must not scroll horizontally");
        geometry.MainOverflow.Should().BeInRange(0, 1, "the page should rely on bounded internal scroll regions, not main viewport overflow");
        // Narrow layouts stack the fixed-size filter controls above the scroll area.
        // Bound the scrolling region itself so 500 rows cannot expand the page.
        geometry.WorkspaceHeight.Should().BeInRange(1, geometry.Height + 352, "long fixture data must not grow the entire workspace");
        if (state.StartsWith("list", StringComparison.Ordinal))
            geometry.ListHeight.Should().BeInRange(1, geometry.Height);
        else
            geometry.DetailHeight.Should().BeInRange(1, geometry.Height);
        return geometry;
    }

    private sealed record WorkItemLoadGeometry(string Language, string State, int Width, int Height,
        int DocumentOverflow, int MainOverflow, double ListHeight, int ListScrollHeight, double DetailHeight, double WorkspaceHeight);
}
