using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> PinnedFileRecoveryCases =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        from member in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english, member };

    [Theory]
    [MemberData(nameof(PinnedFileRecoveryCases))]
    public async Task File_detail_503_retries_the_pinned_version_and_history_page(int width, int height, bool english, bool member)
    {
        const string pinnedId = "78731000-0000-0000-0000-000000000001";
        await using var context = await _fixture.CreateContextAsync(new("pinned-file-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/files?fileNameSearchFixture=load&pinnedFileRecovery=true", english, member);
        await page.Locator(".dashboard-scope-bar select").SelectOptionAsync("dashboard-test");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = Text("刷新", "Refresh"), Exact = true });
        await Expect(refresh).ToBeEnabledAsync();

        var search = page.GetByLabel(Text("專案檔名", "Project file name"), new() { Exact = true });
        await search.FillAsync("LOAD-FILE-500");
        await search.PressAsync("Enter");
        var rows = page.GetByRole(AriaRole.Region, new() { Name = Text("受管檔案清單", "Managed file list"), Exact = true }).Locator("tbody tr");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows.First).ToContainTextAsync("LOAD-FILE-500");
        await Expect(refresh).ToBeEnabledAsync();

        var detail = page.Locator(".domain-detail-panel");
        var history = detail.GetByRole(AriaRole.Navigation, new() { Name = Text("版本歷史分頁", "Version history pagination"), Exact = true });
        await history.GetByRole(AriaRole.Button, new() { Name = Text("下一頁版本", "Next versions"), Exact = true }).PressAsync("Enter");
        var offset = Text("本頁起點 25，", "Page offset 25,");
        await Expect(history).ToContainTextAsync(offset);
        var pin = detail.Locator(".file-history-list").GetByRole(AriaRole.Button).Filter(new() { HasText = pinnedId });
        await pin.PressAsync("Enter");

        var alert = detail.GetByRole(AriaRole.Alert).Filter(new()
        {
            HasTextRegex = new("503|無法載入檔案詳情或權限|Could not load file details or rights")
        });
        await Expect(alert).ToBeVisibleAsync();
        await alert.ScrollIntoViewIfNeededAsync();
        await CaptureAsync("pin-failed");
        await Expect(alert).ToContainTextAsync("503", new() { Timeout = 3_000 });
        await Expect(alert).Not.ToContainTextAsync("SYNTHETIC-PINNED-FILE-DIAGNOSTIC");
        await Expect(detail.Locator(".rights-list")).ToHaveCountAsync(0);
        await Expect(detail.GetByRole(AriaRole.Button, new() { Name = Text("查核下載授權並讀取", "Check download access and read") })).ToHaveCountAsync(0);

        var retry = alert.GetByRole(AriaRole.Button, new() { Name = Text("重試讀取檔案", "Retry file read"), Exact = true });
        await Expect(retry).ToBeFocusedAsync();
        if (english) await retry.ClickAsync();
        else await page.Keyboard.PressAsync("Enter");
        var heading = detail.GetByRole(AriaRole.Heading, new() { NameRegex = new("^LOAD-FILE-500") });
        await Expect(heading).ToBeFocusedAsync();
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(detail.GetByRole(AriaRole.Region, new() { Name = Text("版本中繼資料與歷史", "Version metadata and history"), Exact = true })).ToBeVisibleAsync();
        await Expect(history).ToContainTextAsync(offset);
        await Expect(detail.GetByText(pinnedId, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(detail.GetByText(Text("v1 （固定版本）", "v1 (pinned)"), new() { Exact = true })).ToBeVisibleAsync();
        var rights = detail.Locator(".rights-list article");
        await Expect(rights).ToHaveCountAsync(member ? 5 : 6);
        await Expect(rows).ToHaveCountAsync(1);
        await CaptureAsync("pin-readback");

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var file = $"pinned-file-{width}-{(english ? "en" : "zh-Hant")}-{(member ? "member" : "admin")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, file) });
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
        }
    }
}
