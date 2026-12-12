using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Discussion_500_replies_stay_on_the_original_thread_and_read_back_after_failure(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("discussion-reply", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/discussions?domainLoad=discussions&discussionRecovery=true", english, member: !english);
        var pagination = page.Locator(".discussion-pagination");
        var more = page.GetByRole(AriaRole.Button, new() { Name = english ? "Load more discussions" : "載入更多討論" });
        for (var count = 100; count < 500; count += 100)
        {
            await Expect(pagination).ToContainTextAsync(count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await more.PressAsync("Enter");
        }
        await Expect(pagination).ToContainTextAsync("500");
        var lastPage = page.GetByRole(AriaRole.Button, new() { Name = english ? "Page 34" : "第 34 頁", Exact = true });
        await lastPage.PressAsync("Enter");
        var last = page.Locator(".discussion-list-item").Filter(new() { HasText = "LOAD-DISCUSSION-500" });
        await last.PressAsync("Enter");
        var thread = page.GetByRole(AriaRole.Region, new() { Name = english ? "Discussion thread" : "討論串", Exact = true });
        await Expect(thread).ToContainTextAsync("DETAIL LOAD-DISCUSSION-500");
        var send = page.GetByRole(AriaRole.Button, new() { Name = english ? "Send" : "送出", Exact = true });
        var editor = page.GetByLabel(english ? "Reply message" : "回覆內容", new() { Exact = true });
        var receipt = page.Locator(".discussion-reply-receipt");
        var errors = page.GetByRole(AriaRole.Alert);
        var read = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh this discussion" : "重新讀取此討論", Exact = true });
        const string confirmed = "Reply from the last page. 保留末頁與發送回執，包含長中英文內容。";
        const string unconfirmed = "Message saved before the response failed. 寫入後回應失敗。";
        await editor.FillAsync(confirmed);
        await editor.PressAsync("Tab");
        await send.PressAsync("Enter");
        try
        {
            await Expect(receipt).ToContainTextAsync("78921000-0000-0000-0000-000000000001", new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-no-receipt");
            throw;
        }
        await Expect(lastPage).ToHaveAttributeAsync("aria-current", "page");
        await Expect(thread.GetByText(confirmed, new() { Exact = true })).ToHaveCountAsync(1);
        await Expect(errors.Filter(new() { HasText = english ? "Could not refresh this discussion" : "無法重新讀取此討論" })).ToBeVisibleAsync();
        await CaptureAsync("confirmed-with-read-error");
        await read.PressAsync("Enter");
        await Expect(errors).ToHaveCountAsync(0);
        await Expect(thread.GetByText(confirmed, new() { Exact = true })).ToHaveCountAsync(1);

        await editor.FillAsync(unconfirmed);
        await editor.PressAsync("Tab");
        await send.PressAsync("Enter");
        await Expect(errors.Filter(new() { HasText = english ? "Could not confirm whether the reply was sent" : "無法確認回覆是否已送出" })).ToBeVisibleAsync();
        await Expect(editor).ToHaveValueAsync(unconfirmed);
        await Expect(send).ToBeDisabledAsync();
        await read.PressAsync("Enter");
        await Expect(errors.Filter(new() { HasText = english ? "Could not refresh this discussion" : "無法重新讀取此討論" })).ToBeVisibleAsync();
        await Expect(send).ToBeDisabledAsync();
        await read.PressAsync("Enter");
        await Expect(thread.Locator(".discussion-message").GetByText(unconfirmed, new() { Exact = true })).ToHaveCountAsync(1);
        await Expect(lastPage).ToHaveAttributeAsync("aria-current", "page");
        await Expect(send).ToBeDisabledAsync();
        await CaptureAsync("uncertain-message-readback");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Start a new reply" : "開始撰寫新回覆", Exact = true }).PressAsync("Enter");
        await Expect(editor).ToHaveValueAsync(string.Empty);
        await Expect(thread.Locator(".discussion-message")).ToHaveCountAsync(3);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"discussion-reply-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
