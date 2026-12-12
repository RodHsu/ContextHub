using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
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
