using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    [InlineData(375, 800, false)]
    [InlineData(375, 800, true)]
    public async Task Storage_500_preserves_confirmed_query_and_inspector_through_switch_failure(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("storage-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/storage?inventoryLoad=true&storageRecovery=true", english);
        var rows = page.Locator(".storage-detail-panel tbody tr");
        var inspector = page.GetByRole(AriaRole.Region, new() { Name = english ? "Row inspector" : "資料列檢視器", Exact = true });
        var input = page.GetByLabel(english ? "Keyword" : "關鍵字", new() { Exact = true });
        var switchTable = Button("memory_item_chunks", "memory_item_chunks");
        var listTable = Button("memory_items", "memory_items");
        var retry = Button("重試資料列查詢", "Retry row query");
        var search = Button("查詢", "Search");
        var last = Button("最後頁", "Last page");
        var alert = page.Locator(".storage-read-error");
        await Expect(rows.First).ToContainTextAsync("LOAD-STORAGE-001");
        await Expect(page.Locator(".storage-info-title")).ToHaveTextAsync(english ? "Memory records and metadata" : "記憶主體與中繼資料");
        await input.FillAsync("LOAD-STORAGE-500");
        await input.PressAsync("Tab");
        await last.PressAsync("Enter");
        try
        {
            await Expect(rows).ToHaveCountAsync(25, new() { Timeout = 2_500 });
            await Expect(rows.Last).ToContainTextAsync("LOAD-STORAGE-500", new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-draft-changed-page");
            throw;
        }
        await rows.Last.GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(inspector).ToContainTextAsync("LOAD-STORAGE-BODY-500");

        await switchTable.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync("503");
        await Expect(listTable).ToHaveAttributeAsync("aria-current", "true");
        await Expect(inspector).ToContainTextAsync("LOAD-STORAGE-BODY-500");
        await Expect(input).ToHaveValueAsync("LOAD-STORAGE-500");
        var feedbackFits = await alert.EvaluateAsync<bool>("""
            error => {
                const text = new Range();
                text.selectNodeContents(error);
                const bounds = error.getBoundingClientRect();
                const button = error.parentElement.querySelector('button').getBoundingClientRect();
                const nextPanel = error.parentElement.nextElementSibling.getBoundingClientRect();
                return text.getBoundingClientRect().bottom <= bounds.bottom + 1 &&
                    bounds.bottom <= button.top + 1 && button.bottom <= nextPanel.top + 1;
            }
            """);
        feedbackFits.Should().BeTrue();
        await CaptureAsync("switch-failed");
        await retry.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(switchTable).ToHaveAttributeAsync("aria-current", "true");
        await Expect(rows.First).ToContainTextAsync("LOAD-STORAGE-001");
        await Expect(page.Locator(".storage-info-title")).ToHaveTextAsync(english
            ? "Retrieval chunks and full-text index sources" : "檢索切塊與全文索引來源");

        await listTable.PressAsync("Enter");
        await Expect(input).ToHaveValueAsync("");
        await input.FillAsync("LOAD-STORAGE-500");
        await search.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(1);
        await input.FillAsync("LOAD-STORAGE-499");
        await input.PressAsync("Tab");
        await Button("刷新", "Refresh").PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows.First).ToContainTextAsync("LOAD-STORAGE-500");
        await Expect(input).ToHaveValueAsync("LOAD-STORAGE-499");
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);
        await CaptureAsync("confirmed-filter");

        ILocator Button(string zh, string en) => page.GetByRole(AriaRole.Button, new() { Name = english ? en : zh, Exact = true });

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"storage-recovery-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
