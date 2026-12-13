using System.Globalization;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> OverviewRecoveryViewports =>
        from viewport in DomainLoadViewportCases.Append((Width: 375, Height: 812, English: false))
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(OverviewRecoveryViewports))]
    public async Task Overview_refresh_localizes_errors_and_clears_an_access_denied_snapshot(int width, int height, bool english)
    {
        var timezone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var expectedBuildInstant = new DateTimeOffset(2026, 4, 12, 0, 30, 0, TimeSpan.Zero);
        await using var context = await _fixture.CreateContextAsync(new("overview-recovery", width, height), timezone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/?uiProfile=dense&overviewRecovery=true", english);
        var content = page.Locator(".operations-desk-release");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "刷新", Exact = true });
        var retry = page.GetByRole(AriaRole.Button, new() { Name = english ? "Retry" : "重試", Exact = true });
        var alert = page.GetByRole(AriaRole.Alert).Filter(new() { HasText = english ? "Overview unavailable" : "總覽目前不可用" });
        var degraded = page.GetByRole(AriaRole.Status).Filter(new() { HasText = english ? "Showing last available data" : "顯示上次成功資料" });
        await Expect(content).ToContainTextAsync("OVERVIEW-VERSION-1");
        await AssertFixtureTimeAsync(content.Locator("time"), expectedBuildInstant, timezone);
        var risk = page.Locator(".operations-desk-risk-table-frame");
        await risk.FocusAsync();
        await Expect(risk).ToBeFocusedAsync();
        await Expect(risk.Locator("tbody tr")).ToHaveCountAsync(3);
        await VerifyRiskDateAsync();
        await Expect(page.Locator(".operations-desk-job-list article")).ToHaveCountAsync(3);
        var message = risk.Locator("summary").First;
        await message.PressAsync("Enter");
        await Expect(risk.Locator("details[open]")).ToHaveCountAsync(1);
        await CaptureAsync("populated");

        await refresh.PressAsync("Enter");
        await Expect(degraded).ToContainTextAsync("503");
        await Expect(content).ToContainTextAsync("OVERVIEW-VERSION-1");
        await CaptureAsync("transient");
        await Expect(degraded).Not.ToContainTextAsync("SYNTHETIC-OVERVIEW-DIAGNOSTIC", new() { Timeout = 2_000 });
        await refresh.PressAsync("Enter");
        await Expect(content).ToContainTextAsync("OVERVIEW-VERSION-3");
        await Expect(alert).ToHaveCountAsync(0);

        await refresh.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync(english ? "Check your administrator access (403)." : "請確認管理權限（403）。");
        await CaptureAsync("denied");
        await Expect(content).ToHaveCountAsync(0);
        await Expect(risk).ToHaveCountAsync(0);
        await Expect(alert).Not.ToContainTextAsync("SYNTHETIC-OVERVIEW-DIAGNOSTIC");
        await retry.PressAsync("Enter");
        await Expect(content).ToContainTextAsync("OVERVIEW-VERSION-5");
        await Expect(alert).ToHaveCountAsync(0);
        await AssertFixtureTimeAsync(content.Locator("time"), expectedBuildInstant, timezone);
        await CaptureAsync("recovered");

        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        await Expect(content).ToContainTextAsync("OVERVIEW-VERSION-1");
        await AssertFixtureTimeAsync(content.Locator("time"), expectedBuildInstant, timezone);
        await VerifyRiskDateAsync();

        async Task VerifyRiskDateAsync()
        {
            var riskTime = risk.Locator("tbody time").First;
            var datetime = await riskTime.GetAttributeAsync("datetime");
            Assert.True(DateTimeOffset.TryParseExact(datetime, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var recordedInstant));
            Assert.Equal(TimeSpan.Zero, recordedInstant.Offset);
            // The sample's original instant is derived from its own ISO value; the release build instant above is a fixed independent fixture value.
            await AssertFixtureTimeAsync(riskTime, recordedInstant, timezone);
        }

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"overview-recovery-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
            var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
            overflow.Should().BeInRange(0, 1);
            var brokenImages = await page.EvaluateAsync<int>(
                "() => [...document.images].filter(image => image.getClientRects().length && image.complete && !image.naturalWidth).length");
            brokenImages.Should().Be(0);
        }
    }
}
