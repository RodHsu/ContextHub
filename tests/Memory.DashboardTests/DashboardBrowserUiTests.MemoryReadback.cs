using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [MemberData(nameof(HelpLocaleViewports))]
    public async Task Memories_500_only_shows_checkpoint_fallback_to_an_administrator(int width, int height, bool english)
    {
        foreach (var member in new[] { false, true })
        {
            await using var context = await _fixture.CreateContextAsync(new("memory-checkpoint-fallback", width, height));
            await using var page = await context.NewPageAsync();
            await OpenInventoryLoadAsync(page, "/memories?inventoryLoad=true&memoryCheckpointFallback=true", english, member);
            var list = page.Locator(".memories-list-panel");
            var rows = list.Locator(".memories-table tbody tr");
            var keyword = page.GetByLabel(english ? "Keyword" : "關鍵字", new() { Exact = true });
            var submit = page.GetByRole(AriaRole.Button, new() { Name = english ? "Search" : "查詢", Exact = true });
            var language = english ? "en" : "zh-Hant";

            await Expect(list.Locator(".panel-title")).ToContainTextAsync("(500)");
            await SearchAsync("checkpoint-fallback-match");
            await Expect(list.Locator(".panel-title")).ToContainTextAsync("(0)");
            var cards = list.Locator(".stack-item");
            await Expect(cards).ToHaveCountAsync(member ? 0 : 2);
            if (!member)
            {
                await Expect(list.GetByText(english ? "Matching conversation checkpoints" : "找到符合的對話暫存紀錄", new() { Exact = true })).ToBeVisibleAsync();
                await Expect(cards.First.Locator(".stack-item-title")).ToHaveTextAsync("暫存原文 CHECKPOINT-EXCERPT-" + new string('A', 128));
                await Expect(cards.First.Locator(".stack-item-copy")).ToContainTextAsync("CHECKPOINT-CONVERSATION-" + new string('C', 128));
                await Expect(cards.First.Locator(".status-badge")).ToHaveTextAsync(english ? "Checkpoint saved, memory not yet created" : "已暫存，尚未寫入記憶");
                await Expect(cards.Last.Locator(".status-badge")).ToHaveTextAsync(english ? "Promotion failed" : "寫入記憶失敗");
                await Expect(cards.Last).ToContainTextAsync("CheckpointError-" + new string('W', 144));
            }
            await CheckOverflowAsync();
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var name = $"memory-checkpoint-fallback-{width}-{language}-{(member ? "member" : "admin")}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, name) });

            await SearchAsync("checkpoint-fallback-timeout");
            await Expect(cards).ToHaveCountAsync(0);
            await Expect(list.Locator(".panel-title")).ToContainTextAsync("(0)");
            await Expect(list.GetByText(english ? "No memories match this search." : "沒有符合條件的記憶。", new() { Exact = true })).ToBeVisibleAsync();
            await SearchAsync("LOAD-MEMORY-500");
            await Expect(rows.First).ToContainTextAsync("LOAD-MEMORY-500");
            await Expect(cards).ToHaveCountAsync(0);

            async Task SearchAsync(string query)
            {
                await keyword.FillAsync(query);
                await submit.PressAsync("Enter");
                await Expect(submit).ToBeEnabledAsync();
            }

            async Task CheckOverflowAsync()
            {
                var overflow = await page.Locator("html, main").Or(cards).EvaluateAllAsync<int[]>(
                    "elements => elements.map(node => node.scrollWidth - node.clientWidth)");
                overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
            }
        }
    }

    [Theory]
    [MemberData(nameof(HelpLocaleViewports))]
    public async Task Memories_500_describes_and_switches_the_shared_summary_mode_by_keyboard(int width, int height, bool english)
    {
        var member = english == (width is 320 or 768 or 1440);
        await using var context = await _fixture.CreateContextAsync(new("memory-summary-help", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/memories?inventoryLoad=true&memorySummaryMode=true", english, member);
        string Text(string zh, string en) => english ? en : zh;
        var help = page.GetByRole(AriaRole.Button, new() { Name = Text("顯示查詢模式說明", "Show query mode help"), Exact = true });
        var tip = help.Locator("..").GetByRole(AriaRole.Tooltip);
        var rows = page.Locator(".memories-table tbody tr");
        var summary = page.GetByRole(AriaRole.Button, new() { Name = Text("查看共用綜合層", "View shared summaries"), Exact = true });
        var current = page.GetByRole(AriaRole.Button, new() { Name = Text("回到目前專案", "Return to current project"), Exact = true });
        var rebuild = page.GetByRole(AriaRole.Button, new() { Name = Text("重建共用綜合層", "Rebuild shared summaries"), Exact = true });
        var mode = page.GetByRole(AriaRole.Combobox, new() { Name = Text("查詢模式", "Query mode"), Exact = true });

        await Expect(rows.First).ToContainTextAsync("LOAD-MEMORY-001");
        await Expect(page.GetByRole(AriaRole.Navigation, new() { Name = Text("記憶條目分頁", "Memory pagination") }))
            .ToContainTextAsync(Text("第 1 頁，共 20 頁", "Page 1 of 20"));
        await Expect(rebuild).ToHaveCountAsync(member ? 0 : 1);
        await help.FocusAsync();
        await Expect(tip).ToContainTextAsync(Text("直接查詢唯讀的共用摘要。", "Searches the read-only shared summaries."));
        await Expect(help).ToHaveAttributeAsync("aria-describedby", await tip.GetAttributeAsync("id") ?? "missing-description");
        await Expect(tip).ToBeVisibleAsync();
        var inside = await tip.EvaluateAsync<bool>("element => { const rect = element.getBoundingClientRect(); return rect.left >= 0 && rect.right <= document.documentElement.clientWidth; }");
        inside.Should().BeTrue();
        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        var artifact = $"memory-summary-help-{width}-{(english ? "en" : "zh-Hant")}-{(member ? "member" : "admin")}.png";
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, artifact) });
        await page.Keyboard.PressAsync("Escape");
        await Expect(tip).ToBeHiddenAsync();
        await Expect(help).ToBeFocusedAsync();

        await summary.PressAsync("Enter");
        await Expect(current).ToBeEnabledAsync();
        await Expect(mode).ToHaveValueAsync("SummaryOnly");
        await Expect(summary).ToHaveCountAsync(0);
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows.First).ToContainTextAsync("LOAD-SUMMARY-001");
        await Expect(rows.First).Not.ToContainTextAsync("LOAD-MEMORY-001");
        await current.PressAsync("Enter");
        await Expect(summary).ToBeEnabledAsync();
        await Expect(mode).ToHaveValueAsync("CurrentOnly");
        await Expect(rows.First).ToContainTextAsync("LOAD-MEMORY-001");
        await Expect(rows.First).Not.ToContainTextAsync("LOAD-SUMMARY-001");
        await Expect(current).ToHaveCountAsync(0);
        var overflow = await page.Locator("html, main").EvaluateAllAsync<int[]>("elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
    }

    public static IEnumerable<object[]> MemorySourceContextViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        from graph in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english, graph };

    [Theory]
    [MemberData(nameof(MemorySourceContextViewports))]
    public async Task Memory_source_context_surfaces_localize_missing_values_and_preserve_identifiers(int width, int height, bool english, bool graph)
    {
        var route = graph ? "graph" : "memories";
        await using var context = await _fixture.CreateContextAsync(new($"source-context-{route}", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, graph
            ? "/graph?domainLoad=graph&sourceContextLocale=true"
            : "/memories?inventoryLoad=true&sourceContextLocale=true", english, member: !english);

        var scope = page.Locator(graph ? ".graph-detail-stack" : ".memory-detail-shell");
        var section = scope.Locator(".memory-detail-section").Filter(new()
        {
            Has = page.GetByText(english ? "Connector" : "連接器", new() { Exact = true })
        });
        var values = section.Locator("dd");
        await SelectMemoryAsync(graph ? 1 : 500);
        var missing = english ? "Not available" : "未提供";
        try
        {
            await Expect(values).ToHaveTextAsync([missing, missing, missing,
                graph ? missing : english ? "No sync recorded" : "無同步紀錄"], new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-missing");
            throw;
        }
        await CaptureAsync("localized-missing");

        await SelectMemoryAsync(graph ? 2 : 499);
        await Expect(values.Nth(0)).ToHaveTextAsync("來源 Connector " + new string('W', 144));
        await Expect(values.Nth(1)).ToHaveTextAsync("a1000000-0000-0000-0000-000000000001");
        await Expect(values.Nth(2)).ToHaveTextAsync("release-" + new string('v', 144));
        if (graph)
            await Expect(values.Nth(3)).ToHaveTextAsync("https://example.com/source/" + new string('a', 144));
        else
            await Expect(values.Nth(3).Locator("time")).ToHaveTextAsync(new Regex(@"^\d{4}/\d{2}/\d{2}"));
        await Expect(section).ToContainTextAsync("browser-tests -> graph-page");
        var overflows = await page.Locator("html, main").Or(values).EvaluateAllAsync<int[]>(
            "elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        overflows.Should().OnlyContain(value => value >= 0 && value <= 1);
        await CaptureAsync("populated-source");

        async Task SelectMemoryAsync(int index)
        {
            var name = $"LOAD-MEMORY-{index:000}";
            if (graph)
            {
                await page.Locator(".graph-view-search-field input").FillAsync(name);
                await page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex(name) }).PressAsync("Enter");
            }
            else
            {
                await page.GetByLabel(english ? "Keyword" : "關鍵字", new() { Exact = true }).FillAsync(name);
                await page.GetByRole(AriaRole.Button, new() { Name = english ? "Search" : "查詢", Exact = true }).PressAsync("Enter");
                await page.Locator(".memories-table tbody tr").Filter(new() { HasText = name }).GetByRole(AriaRole.Button).PressAsync("Enter");
            }
            await Expect(scope).ToContainTextAsync($"LOAD-MEMORY-BODY-{index:000}");
        }

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await section.ScrollIntoViewIfNeededAsync();
            var filename = $"source-context-{route}-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, filename) });
        }
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Memories_500_can_retry_the_exact_last_detail_without_resetting_the_page(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("memory-exact-readback", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/memories?inventoryLoad=true&memoryExactReadback=true", english, member: !english);
        var rows = page.Locator(".memories-table tbody tr");
        var next = page.GetByRole(AriaRole.Button, new() { Name = english ? "Next memories page" : "下一頁記憶", Exact = true });
        var pager = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "Memory pagination" : "記憶條目分頁" });
        var detail = page.Locator(".memory-detail-shell");
        var retry = detail.GetByRole(AriaRole.Button, new() { Name = english ? "Retry memory details" : "重試讀取記憶細節", Exact = true });
        var position = english ? "Page 20 of 20" : "第 20 頁，共 20 頁";
        await ReadInventoryPagesAsync(rows, next, "LOAD-MEMORY", 25);
        await rows.Nth(23).GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(detail).ToContainTextAsync("LOAD-MEMORY-BODY-499");
        await rows.Last.GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(detail.GetByRole(AriaRole.Alert)).ToContainTextAsync(english ? "Could not load the memory" : "無法讀取記憶內容");
        await Expect(detail).Not.ToContainTextAsync("LOAD-MEMORY-BODY-499");
        try
        {
            await Expect(retry).ToBeEnabledAsync(new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-retry-missing");
            throw;
        }
        await Expect(pager).ToContainTextAsync(position);
        await CaptureAsync("exact-detail-failure");
        await retry.PressAsync("Enter");
        await Expect(detail.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        await Expect(detail).ToContainTextAsync("LOAD-MEMORY-BODY-500");
        await Expect(pager).ToContainTextAsync(position);
        await Expect(rows.Last.GetByRole(AriaRole.Button)).ToHaveAttributeAsync("aria-current", "true");
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);
        await CaptureAsync("exact-detail-recovered");
        if (!english)
            await Expect(page.GetByRole(AriaRole.Button, new() { Name = "重建共用綜合層", Exact = true })).ToHaveCountAsync(0);

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await detail.ScrollIntoViewIfNeededAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"memory-exact-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
