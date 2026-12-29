using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> SourceCatalogViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(SourceCatalogViewports))]
    public async Task Sources_500_catalog_distinguishes_empty_missing_and_denied_reads(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("sources-catalog-status", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/sources?sourceLoad=500&sourceCatalogRecovery=true", english);
        var alert = page.Locator(".sources-page-stack > [role=alert]");
        var empty = page.GetByText(english ? "No sources configured" : "尚未建立來源", new() { Exact = true });
        var title = page.Locator("#sources-list-title");
        var metrics = page.Locator(".sources-metric-grid .metric-value-inline");
        var guide = page.Locator(".sources-guide-strip .status-badge");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Save source" : "儲存來源", Exact = true });
        var rows = page.Locator(".sources-list-scroll article");
        var detail = page.Locator(".sources-split-layout .detail-panel");
        var name = page.Locator("#source-config-panel input").First;

        await Expect(alert).ToContainTextAsync("503");
        try
        {
            await Expect(empty).ToHaveCountAsync(0, new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-false-empty", title);
            throw;
        }
        await Expect(title).ToContainTextAsync("(—)");
        await Expect(page.Locator("#sources-list-title + .panel-heading-meta")).ToHaveTextAsync(english
            ? "After a successful sync, the history shows the run, cursor, and latest sync time."
            : "同步成功後，這裡會顯示紀錄、游標和最近同步時間。");
        await Expect(metrics).ToHaveTextAsync(["—", "—", "—", "—"]);
        await CheckGuideCountsAsync("—");
        await Expect(save).ToBeDisabledAsync();
        await CaptureAsync("initial-failure", title);

        await refresh.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(empty).ToBeVisibleAsync();
        await Expect(metrics).ToHaveTextAsync(["0", "0", "0", "0"]);
        await CheckGuideCountsAsync("0");
        await Expect(save).ToBeEnabledAsync();
        await CaptureAsync("confirmed-empty", empty);

        await refresh.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync("503");
        await Expect(empty).ToHaveCountAsync(0);
        await Expect(metrics).ToHaveTextAsync(["—", "—", "—", "—"]);
        await CheckGuideCountsAsync("—");
        await Expect(save).ToBeDisabledAsync();
        await refresh.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(500);
        await rows.Last.GetByRole(AriaRole.Button, new() { Name = english ? "Edit" : "編輯", Exact = true }).PressAsync("Enter");
        await Expect(name).ToHaveValueAsync($"LOAD-SOURCE-500 合成來源 / Synthetic source {new string('W', 140)}");
        await Expect(detail).ToContainTextAsync("LOAD-SOURCE-DETAIL-500");
        await Expect(detail).ToContainTextAsync(english ? "Cursor: before -> after" : "游標：before -> after");
        await CaptureAsync("last-source", detail.Locator(".code-block"));

        await refresh.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync("403");
        await Expect(rows).ToHaveCountAsync(0);
        await Expect(empty).ToHaveCountAsync(0);
        await Expect(metrics).ToHaveTextAsync(["—", "—", "—", "—"]);
        await CheckGuideCountsAsync("—");
        await Expect(detail.Locator(".code-block")).ToHaveCountAsync(0);
        await Expect(name).ToHaveValueAsync(string.Empty);
        await Expect(save).ToBeDisabledAsync();
        await CaptureAsync("access-denied", title);

        await refresh.PressAsync("Enter");
        await Expect(alert).ToHaveCountAsync(0);
        await Expect(rows).ToHaveCountAsync(500);
        await Expect(detail).ToContainTextAsync("LOAD-SOURCE-DETAIL-001");
        await Expect(save).ToBeEnabledAsync();
        var widths = await page.Locator("html, main").EvaluateAllAsync<int[]>(
            "elements => elements.map(node => node.scrollWidth - node.clientWidth)");
        widths.Should().OnlyContain(value => value >= 0 && value <= 1);

        async Task CheckGuideCountsAsync(string count)
        {
            await Expect(guide.Nth(0)).ToContainTextAsync(english ? "Default project" : "預設專案");
            await Expect(guide.Nth(1)).ToHaveTextAsync($"{(english ? "Synced in 24 hours" : "24 小時內同步")} {count}");
            await Expect(guide.Nth(2)).ToHaveTextAsync($"{(english ? "Enabled" : "啟用中")} {count}");
        }

        async Task CaptureAsync(string scene, ILocator target)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await target.ScrollIntoViewIfNeededAsync();
            var filename = $"source-catalog-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, filename) });
        }
    }

    [Theory]
    [InlineData(320, 700, true)]
    [InlineData(390, 844, false)]
    [InlineData(768, 1024, true)]
    [InlineData(1024, 768, false)]
    [InlineData(1440, 900, true)]
    public async Task Sources_500_should_keep_sync_receipt_and_require_catalog_recovery(int width, int height, bool english)
    {
        const string route = "/sources?sourceLoad=500&sourceRecovery=true";
        const string jobId = "78549999-0000-0000-0000-000000000500";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport($"source-recovery-{width}", width, height));
        var page = await context.NewPageAsync();
        if (english)
        {
            await LoginAndOpenAsync(page, "/preferences");
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
        }
        else
        {
            await LoginAndOpenAsync(page, route);
        }

        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        var rows = page.Locator(".sources-list-scroll article");
        await Expect(rows).ToHaveCountAsync(500);
        var sync = rows.Last.GetByRole(AriaRole.Button, new() { Name = english ? "Sync now" : "立即同步", Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Save source" : "儲存來源", Exact = true });
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        var stale = page.Locator(".sources-page-stack > [role=alert]");
        var receipt = page.GetByRole(AriaRole.Status).Filter(new() { HasText = jobId });
        var detail = page.Locator(".sources-split-layout .detail-panel .code-block");
        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        await sync.FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        try
        {
            await Expect(sync).ToBeDisabledAsync(new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("busy-failed");
            throw;
        }
        await page.Keyboard.PressAsync("Enter");
        var duringSync = rows.Nth(497).GetByRole(AriaRole.Button, new() { NameRegex = new("LOAD-SOURCE-498") });
        await duringSync.PressAsync("Space");
        await Expect(detail).ToContainTextAsync("LOAD-SOURCE-DETAIL-498");
        await Expect(stale).ToContainTextAsync(english ? "Showing the last available data" : "保留最後一份可用資料");
        await Expect(stale).ToContainTextAsync("503");
        await Expect(receipt).ToBeVisibleAsync();
        await Expect(detail).ToContainTextAsync("LOAD-SOURCE-DETAIL-498");
        await Expect(rows).ToHaveCountAsync(500);

        var cached = rows.Nth(498).GetByRole(AriaRole.Button, new() { NameRegex = new("LOAD-SOURCE-499") });
        await cached.FocusAsync();
        await page.Keyboard.PressAsync("Space");
        await Expect(detail).ToContainTextAsync("LOAD-SOURCE-DETAIL-499");
        await Expect(stale).ToBeVisibleAsync();
        await Expect(save).ToBeDisabledAsync();
        await Expect(sync).ToBeDisabledAsync();
        await Expect(receipt).ToBeVisibleAsync();
        await stale.ScrollIntoViewIfNeededAsync();
        await CaptureAsync("stale-catalog");

        await refresh.ClickAsync();
        await Expect(stale).ToHaveCountAsync(0);
        await Expect(save).ToBeEnabledAsync();
        await Expect(sync).ToBeEnabledAsync();
        await Expect(receipt).ToBeVisibleAsync();
        await Expect(detail).ToContainTextAsync("LOAD-SOURCE-DETAIL-499");
        await receipt.ScrollIntoViewIfNeededAsync();
        await CaptureAsync("recovered");

        await sync.ClickAsync();
        var refusal = page.Locator(".source-sync-feedback[role=alert]");
        await Expect(refusal).ToContainTextAsync(english ? "Queue source sync failed" : "排入來源同步失敗");
        await Expect(refusal).ToContainTextAsync("409");
        await Expect(receipt).ToBeVisibleAsync();
        await refusal.ScrollIntoViewIfNeededAsync();
        await CaptureAsync("queue-refused");

        await sync.ClickAsync();
        await Expect(refusal).ToContainTextAsync(english ? "The request may have been accepted" : "送出狀態不明");
        await Expect(refusal).ToContainTextAsync("503");
        await Expect(receipt).ToBeVisibleAsync();
        await CaptureAsync("queue-unconfirmed");

        var edit = rows.Last.GetByRole(AriaRole.Button, new() { Name = english ? "Edit" : "編輯", Exact = true });
        await edit.ClickAsync();
        var name = page.Locator("#source-config-panel input").First;
        await Expect(name).ToHaveValueAsync($"LOAD-SOURCE-500 合成來源 / Synthetic source {new string('W', 140)}");
        const string updatedName = "LOAD-SOURCE-500 更新名稱 / Updated source name";
        await name.FillAsync(updatedName);
        await save.ClickAsync();
        await Expect(save).ToBeDisabledAsync();
        await rows.Nth(496).GetByRole(AriaRole.Button, new() { NameRegex = new("LOAD-SOURCE-497") }).PressAsync("Space");
        await Expect(rows.Last.GetByRole(AriaRole.Button, new() { Name = updatedName, Exact = true })).ToBeVisibleAsync();
        await Expect(detail).ToContainTextAsync("LOAD-SOURCE-DETAIL-497");
        await CaptureAsync("saved-selection-preserved");

        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);

        async Task CaptureAsync(string scene)
        {
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"source-recovery-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }

    [Theory]
    [InlineData(320, 700)]
    [InlineData(390, 844)]
    [InlineData(768, 1024)]
    [InlineData(1024, 768)]
    [InlineData(1440, 900)]
    public async Task Sources_500_backing_records_should_keep_list_actions_usable(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport($"source-load-{width}", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/sources?sourceLoad=500");

        await CheckAsync("zh-Hant", "編輯", "立即同步");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/sources?sourceLoad=500").ToString());
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await CheckAsync("en", "Edit", "Sync now");

        async Task CheckAsync(string language, string editLabel, string syncLabel)
        {
            await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
            var toggle = page.Locator(".sources-toggle-shell");
            await Expect(toggle).ToBeVisibleAsync();
            var availability = await toggle.EvaluateAsync<double[]>(
                """
                box => {
                    const control = box.querySelector('.toggle-field');
                    const outer = box.getBoundingClientRect();
                    const inner = control.getBoundingClientRect();
                    return [outer.left, outer.right, inner.left, inner.right, control.scrollWidth, control.clientWidth];
                }
                """);
            availability[2].Should().BeGreaterThanOrEqualTo(availability[0] - 1);
            availability[3].Should().BeLessThanOrEqualTo(availability[1] + 1);
            availability[4].Should().BeLessThanOrEqualTo(availability[5] + 1);
            var list = page.Locator(".sources-list-scroll");
            var rows = list.Locator("article");
            await Expect(rows).ToHaveCountAsync(500);
            await Expect(rows.First).ToContainTextAsync("LOAD-SOURCE-001");
            var last = rows.Last;
            await Expect(last).ToContainTextAsync("LOAD-SOURCE-500");
            await Expect(list).ToBeVisibleAsync();
            await last.ScrollIntoViewIfNeededAsync();
            var edit = last.GetByRole(AriaRole.Button, new() { Name = editLabel, Exact = true });
            var sync = last.GetByRole(AriaRole.Button, new() { Name = syncLabel, Exact = true });
            await Expect(edit).ToBeVisibleAsync();
            await Expect(sync).ToBeVisibleAsync();
            await using var measured = await page.WaitForFunctionAsync(
                """
                () => {
                    const row = document.querySelector('.sources-list-scroll .stack-list > article:last-child');
                    if (!row?.isConnected) return false;
                    const [a, b] = Array.from(row.querySelectorAll('.stack-item-actions button')).map(button => button.getBoundingClientRect());
                    const card = row.getBoundingClientRect();
                    if (!card.width || !a?.width || !b?.width) return false;
                    const within = rect => rect.left >= card.left - 1 && rect.right <= card.right + 1 && rect.width > 0 && rect.height > 0;
                    const overlap = a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top;
                    return [within(a) && within(b) && !overlap ? 1 : 0, card.left, card.right, a.left, a.right, a.top, a.bottom, b.left, b.right, b.top, b.bottom];
                }
                """);
            var controls = await measured.JsonValueAsync<double[]>();
            if (controls[0] != 1)
            {
                Directory.CreateDirectory(_fixture.ArtifactDirectory);
                await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"source-load-{width}-{language}-overlap.png") });
            }
            controls[0].Should().Be(1, "both source actions should be inside the card; bounds: {0}", string.Join(", ", controls));

            var geometry = await list.EvaluateAsync<int[]>(
                """
                region => [innerWidth, innerHeight, region.clientHeight, region.scrollHeight, region.tabIndex,
                    document.documentElement.scrollWidth - document.documentElement.clientWidth]
                """);
            geometry[0].Should().Be(width);
            geometry[2].Should().BeInRange(1, geometry[1]);
            geometry[3].Should().BeGreaterThan(geometry[2]);
            geometry[4].Should().Be(0);
            geometry[5].Should().BeInRange(0, 1);
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"source-load-{width}-{language}-list.png") });

            await edit.ClickAsync();
            var name = page.Locator("#source-config-panel input").First;
            await Expect(name).ToHaveValueAsync($"LOAD-SOURCE-500 合成來源 / Synthetic source {new string('W', 140)}");
            await Expect(page.Locator(".sources-split-layout .detail-panel .code-block")
                .Filter(new() { HasText = "LOAD-SOURCE-DETAIL-500" })).ToBeVisibleAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"source-load-{width}-{language}-edit.png") });
        }
    }
}
