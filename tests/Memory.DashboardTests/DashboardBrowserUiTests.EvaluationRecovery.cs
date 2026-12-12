using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(320, 700, true)]
    [InlineData(390, 844, false)]
    [InlineData(768, 1024, true)]
    [InlineData(1024, 768, false)]
    [InlineData(1440, 900, true)]
    public async Task Evaluation_500_should_keep_runs_with_their_suite_and_recover(int width, int height, bool english)
    {
        const string route = "/evaluation?domainLoad=evaluation&evaluationRunFixture=true";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport($"evaluation-recovery-{width}", width, height));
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
        var suites = page.Locator(".evaluation-split-layout > section:first-child article");
        await Expect(suites).ToHaveCountAsync(500);
        var last = suites.Last;
        var lastName = last.GetByRole(AriaRole.Button, new() { NameRegex = new("LOAD-SUITE-500") });
        var lastRun = last.GetByRole(AriaRole.Button, new() { Name = english ? "Run" : "執行", Exact = true });
        var previousName = suites.Nth(498).GetByRole(AriaRole.Button, new() { NameRegex = new("LOAD-SUITE-499") });
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true });
        var detail = page.Locator(".evaluation-split-layout .detail-panel");
        var suiteName = detail.Locator(".definition-grid dd").First;
        var error = detail.GetByRole(AriaRole.Alert);

        await lastRun.PressAsync("Enter");
        await Expect(lastRun).ToBeDisabledAsync();
        await Expect(detail.GetByRole(AriaRole.Status)).ToContainTextAsync(english ? "Running this evaluation suite" : "正在執行這個評測組");
        await Expect(detail.GetByText("合成案例 / Synthetic case", new() { Exact = true })).ToBeVisibleAsync();
        await previousName.PressAsync("Space");
        await Expect(suiteName).ToContainTextAsync("LOAD-SUITE-499");
        await refresh.ClickAsync();
        await Expect(lastRun).ToBeEnabledAsync();
        await Expect(suiteName).ToContainTextAsync("LOAD-SUITE-499");
        await Expect(detail.GetByText("EVAL-RESULT-1", new() { Exact = false })).ToHaveCountAsync(0);

        await lastName.PressAsync("Enter");
        try
        {
            await Expect(detail.GetByText("EVAL-RESULT-1", new() { Exact = false })).ToBeVisibleAsync(new() { Timeout = 2_500 });
        }
        catch
        {
            await CaptureAsync("baseline-result-lost");
            throw;
        }
        await CaptureAsync("previous-result");

        var runSelected = detail.GetByRole(AriaRole.Button, new() { Name = english ? "Run selected suite" : "執行目前評測組", Exact = true });
        await runSelected.ClickAsync();
        await Expect(error).ToContainTextAsync(english ? "Run evaluation failed" : "執行評測失敗");
        await Expect(error).ToContainTextAsync("503");
        await Expect(detail.GetByText("EVAL-RESULT-1", new() { Exact = false })).ToBeVisibleAsync();
        await CaptureAsync("retryable-error");

        await runSelected.ClickAsync();
        await Expect(error).ToHaveCountAsync(0);
        await Expect(detail.GetByText("EVAL-RESULT-3", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(detail.GetByText("EVAL-RESULT-1", new() { Exact = false })).ToHaveCountAsync(0);
        await Expect(last.Locator("time")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        await Expect(suites).ToHaveCountAsync(500);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);
        await CaptureAsync("recovered-result");

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"evaluation-recovery-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png") });
        }
    }
}
