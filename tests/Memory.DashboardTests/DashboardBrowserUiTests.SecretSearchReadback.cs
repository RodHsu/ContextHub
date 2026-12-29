using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> SecretSearchViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(SecretSearchViewports))]
    public async Task Secrets_500_search_uses_localized_state_and_retries_the_selected_permissions(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("secret-search-readback", width, height), "Pacific/Honolulu");
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/secrets?domainLoad=secrets&secretRightsRecovery=true", english);
        var search = page.GetByLabel(Text("搜尋目前畫面", "Search this page"), new() { Exact = true });
        var names = page.Locator(".domain-list-panel .credential-name-button");
        var detail = page.Locator(".domain-detail-panel");
        var status = detail.GetByRole(AriaRole.Alert);
        var retry = detail.GetByRole(AriaRole.Button, new() { Name = Text("重試讀取權限", "Retry permissions"), Exact = true });
        await Expect(names).ToHaveCountAsync(500);

        await search.FillAsync(Text("已撤銷", "Revoked"));
        try
        {
            await Expect(names).ToHaveCountAsync(1, new() { Timeout = 2_000 });
        }
        catch (PlaywrightException)
        {
            await CaptureAsync("localized-filter-baseline");
            throw;
        }
        await Expect(names.First).ToContainTextAsync("LOAD-SECRET-500");
        await names.First.PressAsync("Enter");
        await Expect(status).ToBeVisibleAsync();
        await CaptureAsync("permission-read-failure");
        await Expect(status).ToContainTextAsync("503", new() { Timeout = 2_000 });
        await Expect(status).Not.ToContainTextAsync("SYNTHETIC-RIGHTS-DIAGNOSTIC");
        await Expect(detail.Locator(".rights-list")).ToHaveCountAsync(0);
        await retry.PressAsync("Enter");
        await Expect(status).ToHaveCountAsync(0);
        await Expect(detail.Locator(".rights-list article")).ToHaveCountAsync(7);
        await Expect(detail.Locator(".rights-list")).ToContainTextAsync("secret.metadata");
        await Expect(detail.Locator(".rights-list")).ToContainTextAsync("secret.reveal");
        await Expect(detail.GetByText(Text("Foundation 拒絕", "Foundation denies"), new() { Exact = true })).ToBeVisibleAsync();
        await Expect(names.First).ToHaveAttributeAsync("aria-current", "true");
        await Expect(page.Locator(".domain-list-panel tbody time")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        await CaptureAsync("selected-readback");

        await search.FillAsync("NO-SYNTHETIC-SECRET-CREDENTIAL-MATCH");
        await Expect(names).ToHaveCountAsync(0);
        await Expect(page.Locator(".domain-list-panel").GetByText(Text("找不到相符憑證", "No matching credentials"), new() { Exact = true })).ToBeVisibleAsync();
        await CaptureAsync("empty-search");
        await search.FillAsync(Text("API 權杖", "API token"));
        await Expect(names).ToHaveCountAsync(500);
        await search.FillAsync("Revoked");
        await Expect(names).ToHaveCountAsync(1);
        await Expect(names.First).ToContainTextAsync("LOAD-SECRET-500");

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var fileName = $"secret-search-{width}-{(english ? "en" : "zh-Hant")}-{scene}.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, fileName) });
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
        }
    }
}
