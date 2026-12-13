using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> InventoryKeyboardSearchCases =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        from memory in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english, memory };

    [Theory]
    [MemberData(nameof(InventoryKeyboardSearchCases))]
    public async Task Inventory_500_keyword_fields_submit_search_with_enter(int width, int height, bool english, bool memory)
    {
        var route = memory ? "memories" : "storage";
        var prefix = memory ? "LOAD-MEMORY" : "LOAD-STORAGE";
        await using var context = await _fixture.CreateContextAsync(new("inventory-keyboard-search", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, $"/{route}?inventoryLoad=true", english, member: memory);
        if (!memory) await page.GetByRole(AriaRole.Button, new() { Name = "memory_items", Exact = true }).PressAsync("Enter");
        var rows = page.Locator(memory ? ".memories-table tbody tr" : ".storage-detail-panel tbody tr");
        var keyword = page.GetByLabel(english ? "Keyword" : "關鍵字", new() { Exact = true });
        var search = page.GetByRole(AriaRole.Button, new() { Name = english ? "Search" : "查詢", Exact = true });
        await Expect(rows).ToHaveCountAsync(25);
        await Expect(rows.First).ToContainTextAsync($"{prefix}-001");
        await keyword.FillAsync($"{prefix}-500");
        await Expect(rows.First).ToContainTextAsync($"{prefix}-001");
        await RecordInventoryLoadAsync(page, route, width, english, 25, "keyboard-draft");
        await keyword.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows.First).ToContainTextAsync($"{prefix}-500");
        await RecordInventoryLoadAsync(page, route, width, english, 1, "enter-search-last");
        await rows.First.GetByRole(AriaRole.Button).PressAsync("Enter");
        var details = page.Locator(memory ? ".memory-detail-shell" : ".storage-inspector-panel");
        await Expect(details).ToContainTextAsync($"{prefix}-BODY-500");

        if (memory)
        {
            await keyword.ClearAsync();
            await keyword.PressAsync("Enter");
        }
        else
        {
            var clear = page.GetByRole(AriaRole.Button, new() { Name = english ? "Clear" : "清除", Exact = true });
            await clear.PressAsync("Enter");
        }
        await Expect(keyword).ToHaveValueAsync(string.Empty);
        await Expect(rows).ToHaveCountAsync(25);
        await Expect(rows.First).ToContainTextAsync($"{prefix}-001");
        await keyword.FillAsync($"{prefix}-500");
        await search.ClickAsync();
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows.First).ToContainTextAsync($"{prefix}-500");
        await RecordInventoryLoadAsync(page, route, width, english, 1, "button-search-last");
    }

    [Theory]
    [InlineData(390, 844, false)]
    [InlineData(1440, 900, true)]
    public async Task Inventory_500_memories_can_submit_references_and_select_after_leaving_the_field(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("memory-reference-keyboard-search", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/memories?inventoryLoad=true", english, member: true);
        var rows = page.Locator(".memories-table tbody tr");
        await Expect(rows).ToHaveCountAsync(25);
        await page.GetByRole(AriaRole.Combobox, new() { NameRegex = new Regex(english ? "^Query mode\\b" : "^查詢模式") })
            .SelectOptionAsync("CurrentPlusReferencedProjects");
        await page.Locator(".filter-advanced > summary").PressAsync("Enter");
        await page.GetByLabel(english ? "Keyword" : "關鍵字", new() { Exact = true }).FillAsync("LOAD-MEMORY-500");
        var referenced = page.GetByLabel(english ? "Referenced projects" : "參考專案", new() { Exact = true });
        await referenced.FillAsync("dashboard-test-secondary");
        await referenced.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows.First).ToContainTextAsync("LOAD-MEMORY-500");
        await referenced.PressAsync("Tab");
        await rows.First.GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(page.Locator(".memory-detail-shell")).ToContainTextAsync("LOAD-MEMORY-BODY-500");
        await RecordInventoryLoadAsync(page, "memories", width, english, 1, "reference-search-after-blur");
    }

    [Theory]
    [InlineData(320, 700, false)]
    [InlineData(390, 844, true)]
    [InlineData(768, 1024, false)]
    [InlineData(1024, 768, true)]
    [InlineData(1440, 900, true)]
    public async Task Inventory_500_memories_pages_and_reads_last_item(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("memory-inventory-load", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/memories?inventoryLoad=true", english, member: true);
        var rows = page.Locator(".memories-table tbody tr");
        var next = page.GetByRole(AriaRole.Button, new() { Name = english ? "Next memories page" : "下一頁記憶" });
        await ReadInventoryPagesAsync(rows, next, "LOAD-MEMORY", 25);
        await rows.Last.GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(page.Locator(".memory-detail-shell")).ToContainTextAsync("LOAD-MEMORY-BODY-500");
        await RecordInventoryLoadAsync(page, "memories", width, english, 25, "read-last-page");
        await page.GetByLabel(english ? "Keyword" : "關鍵字", new() { Exact = true }).FillAsync("LOAD-MEMORY-500");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Search" : "查詢", Exact = true }).ClickAsync();
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows.First).ToContainTextAsync("LOAD-MEMORY-500");
        await RecordInventoryLoadAsync(page, "memories", width, english, 1, "search-last");
    }

    [Fact]
    public async Task Inventory_500_memories_retries_the_same_page_on_wide_desktop()
    {
        await using var context = await _fixture.CreateContextAsync(new("memory-inventory-wide-retry", 1600, 900));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/memories?inventoryLoad=true&inventoryRetryFixture=true", english: true, member: true);
        var rows = page.Locator(".memories-table tbody tr");
        await Expect(rows.First).ToContainTextAsync("LOAD-MEMORY-001");
        var next = page.GetByRole(AriaRole.Button, new() { Name = "Next memories page" });
        await next.PressAsync("Enter");
        await Expect(page.GetByText("Could not load memories", new() { Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Retry", Exact = true }).PressAsync("Enter");
        await Expect(rows.First).ToContainTextAsync("LOAD-MEMORY-026");
        var pager = page.GetByRole(AriaRole.Navigation, new() { Name = "Memory pagination" });
        var inside = await pager.EvaluateAsync<bool>("pager => pager.getBoundingClientRect().bottom <= pager.parentElement.getBoundingClientRect().bottom + 1");
        inside.Should().BeTrue();
        await RecordInventoryLoadAsync(page, "memories", 1600, true, 25, "retry-page-2");
        await page.Locator("#memory-project-query").FillAsync("different-project");
        await Expect(next).ToBeDisabledAsync();
    }

    [Theory]
    [InlineData(320, 700, false)]
    [InlineData(390, 844, true)]
    [InlineData(768, 1024, false)]
    [InlineData(1024, 768, true)]
    [InlineData(1440, 900, true)]
    public async Task Inventory_500_files_pages_and_reads_last_item(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("file-inventory-load", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/files?fileNameSearchFixture=load", english, member: true);
        await page.Locator(".dashboard-scope-bar select").SelectOptionAsync("dashboard-test");
        var rows = page.GetByRole(AriaRole.Region, new() { Name = english ? "Managed file list" : "受管檔案清單" }).Locator("tbody tr");
        var next = page.GetByRole(AriaRole.Button, new() { Name = english ? "Next files" : "下一頁檔案", Exact = true });
        await ReadInventoryPagesAsync(rows, next, "LOAD-FILE", 25);
        await rows.Last.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^LOAD-FILE-500") }).PressAsync("Enter");
        await Expect(page.GetByRole(AriaRole.Heading, new() { NameRegex = new Regex("^LOAD-FILE-500") })).ToBeVisibleAsync();
        await RecordInventoryLoadAsync(page, "files", width, english, 25, "read-last-page");
    }

    [Theory]
    [InlineData(320, 700, false)]
    [InlineData(390, 844, true)]
    [InlineData(768, 1024, false)]
    [InlineData(1024, 768, true)]
    [InlineData(1440, 900, true)]
    public async Task Inventory_500_jobs_pages_and_reads_last_payload(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("job-inventory-load", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/jobs?inventoryLoad=true", english);
        var region = page.GetByRole(AriaRole.Region, new() { Name = english ? "Background job list" : "背景工作清單" });
        var rows = region.Locator("tbody tr");
        var next = page.GetByRole(AriaRole.Button, new() { Name = english ? "Next jobs page" : "下一頁工作" });
        await ReadInventoryPagesAsync(rows, next, "LOAD-JOB", 25);
        await rows.Last.GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(page.Locator(".job-detail-id")).ToHaveTextAsync("78710000-0000-0000-0000-000000000500");
        await Expect(page.Locator(".detail-panel .code-block").Filter(new() { HasText = "LOAD-JOB-500" })).ToBeVisibleAsync();
        await RecordInventoryLoadAsync(page, "jobs", width, english, 25, "read-last-page");
    }

    [Theory]
    [InlineData(320, 700, false)]
    [InlineData(390, 844, true)]
    [InlineData(768, 1024, false)]
    [InlineData(1024, 768, true)]
    [InlineData(1440, 900, true)]
    public async Task Inventory_500_storage_jumps_searches_and_reads_last_row(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("storage-inventory-load", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/storage?inventoryLoad=true", english);
        await page.GetByRole(AriaRole.Button, new() { Name = "memory_items", Exact = true }).PressAsync("Enter");
        var rows = page.Locator(".storage-detail-panel tbody tr");
        await Expect(rows).ToHaveCountAsync(25);
        await Expect(rows.First).ToContainTextAsync("LOAD-STORAGE-001");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Last page" : "最後頁", Exact = true }).ClickAsync();
        await Expect(rows.Last).ToContainTextAsync("LOAD-STORAGE-500");
        await rows.Last.GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(page.Locator(".storage-inspector-panel")).ToContainTextAsync("LOAD-STORAGE-BODY-500");
        await RecordInventoryLoadAsync(page, "storage", width, english, 25, "read-last-page");
        await page.GetByLabel(english ? "Keyword" : "關鍵字").FillAsync("LOAD-STORAGE-500");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Search" : "查詢", Exact = true }).ClickAsync();
        await Expect(rows).ToHaveCountAsync(1);
        await RecordInventoryLoadAsync(page, "storage", width, english, 1, "search-last");
    }

    private async Task OpenInventoryLoadAsync(IPage page, string path, bool english, bool member = false)
    {
        await LoginAndOpenAsync(page, member ? "/account/authentication" : "/operations?fileUsageFixture=true");
        if (english)
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
            await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true", new() { Timeout = 20_000 });
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        }
        await page.GotoAsync(new Uri(_fixture.BaseUri, path).ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true", new() { Timeout = 20_000 });
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
    }

    private static async Task ReadInventoryPagesAsync(ILocator rows, ILocator next, string prefix, int pageSize)
    {
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var marker = new Regex($@"\b{Regex.Escape(prefix)}-\d{{3}}\b", RegexOptions.CultureInvariant);
        for (var first = 1; first <= 500; first += pageSize)
        {
            await Expect(rows.First).ToContainTextAsync($"{prefix}-{first:000}");
            await Expect(rows.Last).ToContainTextAsync($"{prefix}-{first + pageSize - 1:000}");
            await Expect(rows).ToHaveCountAsync(pageSize);
            foreach (var row in await rows.AllTextContentsAsync())
            {
                var id = marker.Match(row);
                id.Success.Should().BeTrue();
                identifiers.Add(id.Value).Should().BeTrue("each record should appear only once across pages");
            }
            if (first + pageSize <= 500) await next.PressAsync("Enter");
        }
        identifiers.Should().HaveCount(500);
        await Expect(next).ToBeDisabledAsync();
    }

    private async Task RecordInventoryLoadAsync(IPage page, string route, int width, bool english, int visibleRows, string action)
    {
        var name = $"{route}-inventory-500-{width}-{(english ? "en" : "zh-Hant")}-{action}";
        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        var dimensions = await page.EvaluateAsync<int[]>("""
            () => {
                const main = document.querySelector('main');
                const doc = document.documentElement;
                return [innerWidth, innerHeight, doc.scrollWidth - doc.clientWidth, main.scrollWidth - main.clientWidth];
            }
            """);
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"{name}.png") });
        await File.WriteAllTextAsync(Path.Combine(_fixture.ArtifactDirectory, $"{name}.json"),
            JsonSerializer.Serialize(new { route, width, english, backingRecords = 500, visibleRows, action, dimensions }));
        dimensions.Skip(2).Should().OnlyContain(overflow => overflow <= 1);
    }
}
