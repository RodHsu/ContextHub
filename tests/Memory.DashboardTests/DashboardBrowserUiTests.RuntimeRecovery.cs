using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Runtime_refresh_localizes_errors_and_clears_an_access_denied_snapshot(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("runtime-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/runtime?uiProfile=dense&runtimeRecovery=true", english);
        var runtime = page.Locator(".runtime-main-panel");
        var parameters = page.Locator(".runtime-parameters-panel");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "刷新", Exact = true });
        var alert = page.GetByRole(AriaRole.Alert).Filter(new() { HasText = english ? "Runtime parameters" : "執行參數" });
        await Expect(runtime).ToContainTextAsync("RUNTIME-VERSION-1");
        await Expect(runtime.Locator("time").First).ToHaveTextAsync(new Regex(@"^\d{4}/\d{2}/\d{2}"));
        await Expect(parameters).ToContainTextAsync("長執行參數");
        await Expect(parameters).ToContainTextAsync("********");
        await Expect(parameters).Not.ToContainTextAsync("PRIVATE-RUNTIME-SECRET");
        var region = parameters.GetByRole(AriaRole.Region);
        await region.FocusAsync();
        await Expect(region).ToBeFocusedAsync();

        await refresh.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync(english ? "Showing the last available data" : "保留最後一份可用資料");
        await Expect(alert).ToContainTextAsync("503");
        await Expect(alert).Not.ToContainTextAsync("PRIVATE-RUNTIME-DIAGNOSTIC");
        await Expect(runtime).ToContainTextAsync("RUNTIME-VERSION-1");
        await CaptureAsync("transient");
        await refresh.PressAsync("Enter");
        await Expect(runtime).ToContainTextAsync("RUNTIME-VERSION-3");
        await Expect(alert).ToHaveCountAsync(0);

        await refresh.PressAsync("Enter");
        await Expect(alert).ToBeVisibleAsync();
        await CaptureAsync("denied");
        await Expect(runtime).ToHaveCountAsync(0, new() { Timeout = 2_000 });
        await Expect(parameters).ToHaveCountAsync(0);
        await Expect(alert).ToContainTextAsync("403");
        await Expect(alert).Not.ToContainTextAsync("PRIVATE-RUNTIME-DIAGNOSTIC");
        await refresh.PressAsync("Enter");
        await Expect(runtime).ToContainTextAsync("RUNTIME-VERSION-5");
        await Expect(alert).ToHaveCountAsync(0);
        await CaptureAsync("recovered");
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"runtime-recovery-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
