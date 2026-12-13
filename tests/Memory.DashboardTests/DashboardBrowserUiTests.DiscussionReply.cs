using System.Globalization;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> DiscussionDetailViewportCases =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        from member in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english, member };

    [Theory]
    [MemberData(nameof(DiscussionDetailViewportCases))]
    public async Task Discussion_500_failed_batch_preserves_page_and_selection(int width, int height, bool english, bool member)
    {
        await using var context = await _fixture.CreateContextAsync(new("discussion-batch", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/discussions?domainLoad=discussions&discussionBatchRecovery=true", english, member);
        var list = page.Locator(".discussion-list-panel");
        var pagination = list.Locator(".discussion-pagination");
        var more = list.GetByRole(AriaRole.Button, new() { Name = english ? "Load more discussions" : "載入更多討論", Exact = true });
        for (var count = 100; count < 400; count += 100)
        {
            await Expect(pagination).ToContainTextAsync(count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await more.PressAsync("Enter");
        }
        await Expect(pagination).ToContainTextAsync("400");
        var previousLast = pagination.GetByRole(AriaRole.Button, new() { Name = english ? "Page 27" : "第 27 頁", Exact = true });
        await previousLast.PressAsync("Enter");
        await Expect(previousLast).ToHaveAttributeAsync("aria-current", "page");
        await list.Locator(".discussion-list-item").Filter(new() { HasText = "LOAD-DISCUSSION-400" }).PressAsync("Enter");
        var thread = page.Locator(".discussion-thread-panel");
        await Expect(thread).ToContainTextAsync("DETAIL LOAD-DISCUSSION-400");
        await more.PressAsync("Enter");
        var alert = list.GetByRole(AriaRole.Alert);
        try
        {
            await Expect(alert).ToContainTextAsync("503", new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-no-scoped-error");
            throw;
        }
        var retry = list.GetByRole(AriaRole.Button, new() { Name = english ? "Retry loading more discussions" : "重試載入更多討論", Exact = true });
        await Expect(retry).ToBeFocusedAsync();
        await Expect(previousLast).ToHaveAttributeAsync("aria-current", "page");
        await Expect(thread).ToContainTextAsync("DETAIL LOAD-DISCUSSION-400");
        await CaptureAsync("batch-failure");
        await retry.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(pagination).ToContainTextAsync("500");
        await Expect(previousLast).ToHaveAttributeAsync("aria-current", "page");
        await Expect(thread).ToContainTextAsync("DETAIL LOAD-DISCUSSION-400");
        var lastPage = pagination.GetByRole(AriaRole.Button, new() { Name = english ? "Page 34" : "第 34 頁", Exact = true });
        await lastPage.PressAsync("Enter");
        await list.Locator(".discussion-list-item").Filter(new() { HasText = "LOAD-DISCUSSION-500" }).PressAsync("Enter");
        await Expect(thread).ToContainTextAsync("DETAIL LOAD-DISCUSSION-500");
        var overflow = await page.Locator("html, main").EvaluateAllAsync<int[]>("elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
        await CaptureAsync("last-detail-readback");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var language = english ? "en" : "zh-Hant";
            var role = member ? "member" : "admin";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"discussion-batch-{width}-{role}-{language}-{scene}.png") });
        }
    }

    [Theory]
    [MemberData(nameof(DiscussionDetailViewportCases))]
    public async Task Discussion_500_last_detail_recovers_on_the_same_page(int width, int height, bool english, bool member)
    {
        await using var context = await _fixture.CreateContextAsync(new("discussion-detail", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/discussions?domainLoad=discussions&discussionDetailRecovery=true", english, member);
        var lastPage = await OpenLastDiscussionPageAsync(page, english);
        var last = page.Locator(".discussion-list-item").Filter(new() { HasText = "LOAD-DISCUSSION-500" });
        await last.PressAsync("Enter");
        var thread = page.GetByRole(AriaRole.Region, new() { Name = english ? "Discussion thread" : "討論串", Exact = true });
        var alert = thread.GetByRole(AriaRole.Alert);
        var retry = thread.GetByRole(AriaRole.Button, new() { Name = english ? "Retry reading this discussion" : "重試讀取此討論", Exact = true });
        try
        {
            await Expect(alert).ToContainTextAsync(english ? "Could not read this discussion" : "無法讀取此討論", new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-no-detail-retry");
            throw;
        }
        await Expect(lastPage).ToHaveAttributeAsync("aria-current", "page");
        await Expect(retry).ToBeFocusedAsync();
        await AssertNoOverflowAsync();
        await CaptureAsync("last-detail-failure");
        await retry.PressAsync("Enter");
        await Expect(thread).ToContainTextAsync("DETAIL LOAD-DISCUSSION-500");
        await Expect(thread.GetByRole(AriaRole.Heading, new() { Level = 2 })).ToBeFocusedAsync();
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(lastPage).ToHaveAttributeAsync("aria-current", "page");
        await AssertNoOverflowAsync();
        await CaptureAsync("last-detail-readback");

        async Task AssertNoOverflowAsync()
        {
            var overflow = await page.Locator("html, main").EvaluateAllAsync<int[]>("elements => elements.map(node => node.scrollWidth - node.clientWidth)");
            overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
        }

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var language = english ? "en" : "zh-Hant";
            var role = member ? "member" : "admin";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"discussion-detail-{width}-{role}-{language}-{scene}.png") });
        }
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Discussion_500_replies_stay_on_the_original_thread_and_read_back_after_failure(int width, int height, bool english)
    {
        var zone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        await using var context = await _fixture.CreateContextAsync(new("discussion-reply", width, height), zone);
        var page = await context.NewPageAsync();
        const string path = "/discussions?domainLoad=discussions&discussionRecovery=true&discussionReceiptMismatch=true";
        var checkReaderScope = width is 320 or 1440;
        var scenario = checkReaderScope ? path + "&discussionReaderScope=true" : path;
        if (checkReaderScope && english) scenario += "&discussionReaderArchived=true";
        await OpenInventoryLoadAsync(page, scenario, english, member: !english);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        var lastPage = await OpenLastDiscussionPageAsync(page, english);
        var last = page.Locator(".discussion-list-item").Filter(new() { HasText = "LOAD-DISCUSSION-500" });
        await last.PressAsync("Enter");
        var thread = page.GetByRole(AriaRole.Region, new() { Name = english ? "Discussion thread" : "討論串", Exact = true });
        await Expect(thread).ToContainTextAsync("DETAIL LOAD-DISCUSSION-500");
        var send = page.GetByRole(AriaRole.Button, new() { Name = english ? "Send" : "送出", Exact = true });
        var editor = page.GetByLabel(english ? "Reply message" : "回覆內容", new() { Exact = true });
        var receipt = page.GetByRole(AriaRole.Status).And(page.Locator(".discussion-reply-receipt"));
        var reader = page.GetByRole(AriaRole.Combobox, new() { Name = english ? "Reading project" : "讀取身分", Exact = true });
        var originalReader = await reader.InputValueAsync();
        var otherReader = checkReaderScope
            ? (await reader.Locator("option").EvaluateAllAsync<string[]>("options => options.map(option => option.value)"))
                .First(value => (value is "dashboard-test" or "Vital_AirMeet" or "Vital_AirMeet_BackEnd") && value != originalReader)
            : originalReader;
        var errors = page.GetByRole(AriaRole.Alert);
        var read = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh this discussion" : "重新讀取此討論", Exact = true });
        var pendingLabel = english ? "Reply receipt received. Readback is not yet confirmed." : "已收到回覆回執，尚未確認從討論串讀回。";
        var confirmedLabel = english ? "Reply verified in this discussion." : "已從討論串讀回並確認回覆。";
        var refreshError = errors.Filter(new() { HasText = english ? "Could not refresh this discussion" : "無法重新讀取此討論" });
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
        await Expect(refreshError).ToBeVisibleAsync();
        await Expect(receipt).ToContainTextAsync(pendingLabel);
        await Expect(receipt).Not.ToContainTextAsync(confirmedLabel);
        await CaptureAsync("confirmed-with-read-error");

        await Expect(read).ToBeEnabledAsync();
        await read.PressAsync("Enter");
        var missingReplyLabel = english
            ? "The refreshed discussion does not yet include the original reply."
            : "已重新讀取，但這次的討論內容尚未包含原回覆。";
        await Expect(errors.Filter(new() { HasText = missingReplyLabel })).ToBeVisibleAsync();
        await Expect(receipt).ToContainTextAsync(pendingLabel);
        await Expect(receipt).Not.ToContainTextAsync(confirmedLabel);
        await Expect(thread.GetByText(confirmed, new() { Exact = true })).ToHaveCountAsync(1);
        if (checkReaderScope)
        {
            await Expect(thread.Locator(".discussion-heading-side .status-badge"))
                .ToHaveTextAsync(english ? "Archived" : "已關閉");
            await Expect(editor).ToBeDisabledAsync();
        }

        await Expect(read).ToBeEnabledAsync();
        await read.PressAsync("Enter");
        await Expect(errors).ToHaveCountAsync(0);
        await Expect(receipt).ToContainTextAsync(confirmedLabel);
        await Expect(receipt).Not.ToContainTextAsync(pendingLabel);
        await Expect(receipt).ToContainTextAsync("78921000-0000-0000-0000-000000000001");
        var confirmedMessage = thread.Locator(".discussion-message").Filter(new() { HasText = confirmed });
        await Expect(confirmedMessage).ToHaveCountAsync(1);
        var sentAt = new DateTimeOffset(2026, 12, 1, 0, 1, 0, TimeSpan.Zero);
        var localized = TimeZoneInfo.ConvertTime(sentAt, TimeZoneInfo.FindSystemTimeZoneById(zone));
        var timestamp = confirmedMessage.Locator("time");
        await Expect(timestamp).ToHaveAttributeAsync("datetime", sentAt.ToString("O", CultureInfo.InvariantCulture));
        await Expect(timestamp).ToHaveTextAsync(localized.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture));
        await CaptureAsync("confirmed-readback");
        if (checkReaderScope)
        {
            await Expect(read).ToBeEnabledAsync();
            await read.PressAsync("Enter");
            await Expect(refreshError).ToBeVisibleAsync();
            await Expect(receipt).ToContainTextAsync(english
                ? "Reply was previously verified in this discussion."
                : "先前已從討論串讀回並確認回覆。");
            await Expect(receipt).Not.ToHaveTextAsync($"{confirmedLabel} · 78921000-0000-0000-0000-000000000001");
            await CaptureAsync("previously-confirmed-read-error");

            await SelectReaderAndReadLastAsync(otherReader);
            await Expect(thread.Locator(".discussion-reply-receipt[role=status]")).ToHaveTextAsync(string.Empty);
            await Expect(receipt).ToHaveCountAsync(0);
            await Expect(thread.GetByText(confirmed, new() { Exact = true })).ToHaveCountAsync(1);
            await SelectReaderAndReadLastAsync(originalReader);
        }
        else
        {
            await last.PressAsync("Enter");
        }
        await Expect(receipt).ToContainTextAsync(confirmedLabel);
        await Expect(lastPage).ToHaveAttributeAsync("aria-current", "page");
        await Expect(thread.GetByText(confirmed, new() { Exact = true })).ToHaveCountAsync(1);

        await editor.FillAsync(unconfirmed);
        await editor.PressAsync("Tab");
        await send.PressAsync("Enter");
        await Expect(errors.Filter(new() { HasText = english ? "Could not confirm whether the reply was sent" : "無法確認回覆是否已送出" })).ToBeVisibleAsync();
        await Expect(editor).ToHaveValueAsync(unconfirmed);
        await Expect(send).ToBeDisabledAsync();
        await read.PressAsync("Enter");
        await Expect(refreshError).ToBeVisibleAsync();
        await Expect(send).ToBeDisabledAsync();
        if (checkReaderScope)
        {
            await SelectReaderAndReadLastAsync(otherReader);
            await Expect(thread.GetByText(unconfirmed, new() { Exact = true })).ToHaveCountAsync(1);
            await Expect(receipt).ToContainTextAsync(english
                ? "This discussion has an unconfirmed reply."
                : "這個討論串有尚未確認的回覆。");
            await Expect(receipt).Not.ToContainTextAsync(unconfirmed);
            await Expect(editor).ToHaveValueAsync(string.Empty);
            Assert.True(await editor.EvaluateAsync<bool>("element => element.readOnly"));
            await Expect(send).ToBeDisabledAsync();
            await Expect(page.GetByRole(AriaRole.Button, new() { Name = english ? "Start a new reply" : "開始撰寫新回覆", Exact = true })).ToHaveCountAsync(0);
            await CaptureAsync("other-reader-keeps-reply-locked");
            await SelectReaderAndReadLastAsync(originalReader);
            await Expect(editor).ToHaveValueAsync(unconfirmed);
            await Expect(send).ToBeDisabledAsync();
        }
        await Expect(read).ToBeEnabledAsync();
        await read.PressAsync("Enter");
        await Expect(thread.Locator(".discussion-message").GetByText(unconfirmed, new() { Exact = true })).ToHaveCountAsync(1);
        await Expect(receipt).Not.ToContainTextAsync(confirmedLabel);
        await Expect(lastPage).ToHaveAttributeAsync("aria-current", "page");
        await Expect(send).ToBeDisabledAsync();
        await CaptureAsync("uncertain-message-readback");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Start a new reply" : "開始撰寫新回覆", Exact = true }).PressAsync("Enter");
        await Expect(editor).ToHaveValueAsync(string.Empty);
        await Expect(thread.Locator(".discussion-message")).ToHaveCountAsync(3);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);

        async Task SelectReaderAndReadLastAsync(string project)
        {
            await reader.SelectOptionAsync(project);
            await OpenLastDiscussionPageAsync(page, english);
            await last.PressAsync("Enter");
            await Expect(reader).ToHaveValueAsync(project);
            await Expect(thread).ToContainTextAsync("DETAIL LOAD-DISCUSSION-500");
        }

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"discussion-reply-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }

    private static async Task<ILocator> OpenLastDiscussionPageAsync(IPage page, bool english)
    {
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
        return lastPage;
    }
}
