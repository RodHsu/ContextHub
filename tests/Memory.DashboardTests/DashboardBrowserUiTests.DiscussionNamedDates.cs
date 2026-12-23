using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false, "Asia/Taipei", "2026/12/01 08:02:23", "2026/12/01 07:57:17")]
    [InlineData(1440, 900, true, "America/Los_Angeles", "2026/11/30 16:02:23", "2026/11/30 15:57:17")]
    public async Task Discussion_named_dates_keep_original_instants_and_localize_the_composer_hint(
        int width, int height, bool english, string timeZone, string localUpdated, string localCreated)
    {
        var updated = new DateTimeOffset(2026, 12, 1, 0, 2, 23, TimeSpan.Zero);
        var created = new DateTimeOffset(2026, 11, 30, 23, 57, 17, TimeSpan.Zero);
        const string firstId = "78920000-0000-0000-0000-000000000001";
        await using var context = await _fixture.CreateContextAsync(new("discussion-named-dates", width, height), timeZone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/discussions?domainLoad=discussions&discussionNamedDates=true", english);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();

        var row = page.Locator(".discussion-list-scroll").GetByRole(AriaRole.Button, new() { NameRegex = new("^LOAD-DISCUSSION-001") });
        await Expect(row).ToHaveCountAsync(1);
        var listTime = row.Locator(".discussion-list-time time");
        await CheckTimeAsync(listTime, updated, localUpdated);
        await row.PressAsync("Enter");

        var thread = page.GetByRole(AriaRole.Region, new() { Name = Text("討論串", "Discussion thread"), Exact = true });
        var message = thread.Locator($".discussion-message[data-thread-id='{firstId}'][data-message-id='{firstId}']");
        await Expect(message).ToHaveCountAsync(1);
        await Expect(message).ToContainTextAsync("DETAIL LOAD-DISCUSSION-001");
        var headerTime = thread.Locator(".discussion-heading-side time");
        var messageTime = message.Locator(".discussion-message-meta time");
        await CheckTimeAsync(headerTime, updated, localUpdated);
        await CheckTimeAsync(messageTime, created, localCreated);

        // Do not enter, create, or send any data. Opening and cancelling is local UI only.
        var compose = page.Locator(".discussion-compose");
        var launcher = page.GetByRole(AriaRole.Button, new() { Name = Text("建立跨專案討論", "New cross-project discussion"), Exact = true });
        await launcher.PressAsync("Enter");
        var title = compose.GetByLabel(Text("討論標題", "Discussion title"), new() { Exact = true });
        await Expect(title).ToHaveAttributeAsync("placeholder", Text("例如：對齊 API 介面規格", "Example: API contract alignment"));
        await Expect(title).ToHaveValueAsync(string.Empty);
        await compose.GetByRole(AriaRole.Button, new() { Name = Text("取消", "Cancel"), Exact = true }).PressAsync("Enter");
        await Expect(compose).ToHaveCountAsync(0);
        await CheckTimeAsync(headerTime, updated, localUpdated);
        await CheckTimeAsync(messageTime, created, localCreated);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));

        string Text(string zh, string en) => english ? en : zh;

        static async Task CheckTimeAsync(ILocator time, DateTimeOffset expected, string localized)
        {
            await Expect(time).ToHaveAttributeAsync("datetime", expected.ToString("O", CultureInfo.InvariantCulture));
            await Expect(time).ToHaveTextAsync(localized);
        }
    }
}
