using System.Text.RegularExpressions;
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
    public async Task Performance_validates_both_modes_and_clears_denied_results(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("performance-scope", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/performance?uiProfile=dense&performanceScopeFixture=true", english);
        string Label(string zh, string en) => english ? en : zh;
        ILocator Field(string zh, string en) => page.GetByLabel(Label(zh, en), new() { Exact = true });
        var mode = Field("量測模式", "Measurement mode");
        var start = page.GetByRole(AriaRole.Button, new() { Name = Label("開始量測", "Start measurement"), Exact = true });
        var alert = page.Locator(".performance-results-shell").GetByRole(AriaRole.Alert);
        var results = page.Locator(".performance-results-panel");
        var query = Field("查詢文字", "Query");
        var document = Field("測試文件", "Test document");
        var queryText = "合成量測 Synthetic measurement " + new string('W', 138);
        var documentText = string.Concat(Enumerable.Repeat("長中文內容 and populated English text for diagnostics. ", 12));

        await query.FillAsync(queryText);
        await document.FillAsync(documentText);
        await mode.SelectOptionAsync("Iterations");
        var iterations = Field("量測次數", "Measurement iterations");
        await iterations.FillAsync("21");
        await start.PressAsync("Enter");
        await CaptureAsync("invalid");
        await Expect(alert).ToContainTextAsync(Label("量測次數必須介於 1 到 20", "Measurement iterations must be between 1 and 20"),
            new() { Timeout = 2_500 });
        await Expect(results).ToHaveCountAsync(0);
        await iterations.FillAsync("20");
        await start.PressAsync("Enter");
        await Expect(results).ToContainTextAsync(Label("量測 20 次", "Measured iterations: 20"));
        await Expect(page.Locator(".refresh-status-time time")).ToHaveTextAsync(new Regex(@"^\d{4}/\d{2}/\d{2}"));

        await mode.SelectOptionAsync("Duration");
        var duration = Field("量測秒數", "Duration in seconds");
        var cap = Field("最大迭代數", "Maximum iterations");
        await duration.FillAsync("301");
        await cap.FillAsync("500");
        await start.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync(Label("量測秒數必須介於 1 到 300", "Duration must be between 1 and 300 seconds"));
        await duration.FillAsync("20");
        await start.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync("503");
        await Expect(alert).ToContainTextAsync(Label("保留上一次的量測結果", "Showing the previous measurement"));
        await Expect(results).ToContainTextAsync(Label("量測 20 次", "Measured iterations: 20"));
        await Expect(query).ToHaveValueAsync(queryText);
        await Expect(document).ToHaveValueAsync(documentText);
        await AssertPanelLayoutAsync();
        await CaptureAsync("temporary-failure");
        await start.PressAsync("Enter");
        await Expect(results).ToContainTextAsync(Label("量測 500 次", "Measured iterations: 500"));
        await Expect(results.Locator("tbody tr")).ToHaveCountAsync(6);
        await Expect(alert).ToHaveCountAsync(0);
        await AssertPanelLayoutAsync();
        await CaptureAsync("recovered");

        await start.PressAsync("Enter");
        await Expect(alert).ToContainTextAsync("403");
        await Expect(results).ToHaveCountAsync(0);
        await CaptureAsync("denied");
        await start.PressAsync("Enter");
        await Expect(results).ToContainTextAsync(Label("量測 500 次", "Measured iterations: 500"));
        await Expect(alert).ToHaveCountAsync(0);
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);

        async Task AssertPanelLayoutAsync()
        {
            var overlap = await page.EvaluateAsync<double>("""
                () => {
                    const form = document.querySelector(".performance-page-body > .panel");
                    const footer = form.querySelector(".performance-config-footer");
                    const results = document.querySelector(".performance-results-shell");
                    return Math.max(0, footer.getBoundingClientRect().bottom - form.getBoundingClientRect().bottom,
                        form.getBoundingClientRect().bottom - results.getBoundingClientRect().top);
                }
                """);
            overlap.Should().BeInRange(0, 1);
        }

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var name = $"performance-scope-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, name) });
        }
    }
}
