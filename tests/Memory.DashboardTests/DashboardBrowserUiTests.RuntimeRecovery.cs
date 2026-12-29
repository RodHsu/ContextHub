using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> RuntimeParameterLocaleViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(RuntimeParameterLocaleViewports))]
    public async Task Runtime_public_parameters_preserve_raw_values_and_localize_their_labels(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("runtime-parameter-locale", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/runtime?uiProfile=dense&runtimeRecovery=true", english);
        string Text(string zh, string en) => english ? en : zh;
        await CheckAsync();
        await page.ReloadAsync();
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        await CheckAsync();

        async Task CheckAsync()
        {
            await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
            var panel = page.Locator(".runtime-main-panel");
            await Expect(panel.GetByText(Text("向量執行環境", "Embedding runtime"), new() { Exact = true })).ToBeVisibleAsync();
            await Expect(panel.Locator("dt")).ToHaveTextAsync(english
                ? ["Build version", "Build time", "Provider", "Execution provider", "Profile", "Model key", "Dimensions", "Max tokens", "Inference threads", "Batch size", "Batching enabled", "Namespace"]
                : ["建置版本", "建置時間", "提供者", "執行提供者", "設定檔", "模型鍵值", "維度", "最大 Token 數", "推論執行緒", "批次大小", "啟用批次", "命名空間"]);
            await Expect(panel.Locator("time").First).ToHaveTextAsync(new Regex(@"^\d{4}/\d{2}/\d{2}"));
            var region = page.GetByRole(AriaRole.Region, new() { Name = Text("公開參數", "Public parameters"), Exact = true });
            await Expect(region.GetByRole(AriaRole.Columnheader)).ToHaveTextAsync(english ? ["Section", "Key", "Value"] : ["區段", "鍵值", "值"]);
            var provider = region.GetByRole(AriaRole.Row).Filter(new() { HasText = "CPUExecutionProvider" });
            await Expect(provider.GetByRole(AriaRole.Cell)).ToHaveTextAsync(english
                ? ["Embeddings", "Execution provider", "CPUExecutionProvider"]
                : ["向量設定", "執行提供者", "CPUExecutionProvider"]);
            await Expect(provider.GetByRole(AriaRole.Cell).Nth(1)).ToHaveAttributeAsync("title", "Execution Provider");
            await Expect(region).ToContainTextAsync("長執行參數");
            await Expect(region).ToContainTextAsync("********");
            await Expect(region).Not.ToContainTextAsync("PRIVATE-RUNTIME-SECRET");
            await region.FocusAsync();
            await Expect(region).ToBeFocusedAsync();
            var overflow = await page.Locator("html, main").EvaluateAllAsync<int[]>("items => items.map(item => item.scrollWidth - item.clientWidth)");
            overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"runtime-parameter-locale-{width}-{(english ? "en" : "zh-Hant")}.png") });
        }
    }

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
