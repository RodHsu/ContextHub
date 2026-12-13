using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false, false)]
    [InlineData(1440, 900, true, false)]
    [InlineData(375, 812, false, true)]
    [InlineData(1440, 900, true, true)]
    public async Task Token_expiration_list_is_read_only_and_shows_the_same_instant_after_reload(
        int width, int height, bool english, bool personal)
    {
        var zone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var expected = new DateTimeOffset(2031, 4, 26, 1, 15, 0, TimeSpan.Zero);
        var local = TimeZoneInfo.ConvertTime(expected, TimeZoneInfo.FindSystemTimeZoneById(zone))
            .ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
        var path = personal
            ? "/account/tokens?domainLoad=tokens&tokenExpirationSummary=true"
            : "/security?domainLoad=security&tokenExpirationSummary=true";
        await using var context = await _fixture.CreateContextAsync(new("token-expiration-summary", width, height), zone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, path, english, member: personal);

        var regions = personal
            ? new[] { Text("我的存取權杖", "My access tokens") }
            : new[] { Text("我的權杖", "My tokens"), Text("權杖管理", "Token management") };
        await VerifyListsAsync(capture: false);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        await VerifyListsAsync(capture: true);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
        var editorName = Text(
            personal ? "編輯存取權杖權限" : "編輯權杖詳細資料",
            personal ? "Edit access token permissions" : "Edit token details");
        await Expect(page.Locator(".storage-info-panel").Filter(new() { HasText = editorName })).ToHaveCountAsync(0);

        async Task VerifyListsAsync(bool capture)
        {
            for (var index = 0; index < regions.Length; index++)
            {
                var region = page.GetByRole(AriaRole.Region, new() { Name = regions[index], Exact = true });
                var rows = region.Locator("tbody tr");
                await Expect(rows).ToHaveCountAsync(50);
                var first = rows.First;
                var second = rows.Nth(1);
                await Expect(first.Locator("td").First).ToContainTextAsync("LOAD-TOKEN-001");
                await Expect(second.Locator("td").First).ToContainTextAsync("LOAD-TOKEN-002");
                await Expect(first.Locator("td").Nth(1)).ToHaveTextAsync("test-001...FA00");
                var expires = first.Locator(".token-expiration-summary");
                await Expect(expires).ToContainTextAsync(Text("到期時間", "Expires"));
                var time = expires.Locator("time");
                await Expect(time).ToHaveAttributeAsync("datetime", expected.ToString("O", CultureInfo.InvariantCulture));
                await Expect(time).ToHaveTextAsync(local);
                await Expect(first.Locator(".token-last-use-cell")).ToHaveTextAsync(Text("尚未使用", "Never used"));
                var noExpiration = second.Locator(".token-expiration-summary");
                await Expect(noExpiration).ToHaveTextAsync(Text("未設定到期時間", "No expiration set"));
                await Expect(noExpiration.Locator("time")).ToHaveCountAsync(0);

                if (capture)
                {
                    await expires.ScrollIntoViewIfNeededAsync();
                    await page.ScreenshotAsync(new()
                    {
                        Path = Path.Combine(_fixture.ArtifactDirectory, $"token-expiration-summary-{width}-{(personal ? "account" : "security")}-{index}.png")
                    });
                }
            }
        }

        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_authentication_status_failure_and_same_session_readback_are_localized(bool english)
    {
        const string path = "/account/authentication";
        await using var context = await _fixture.CreateContextAsync(new("personal-auth-status-readback", 375, 812));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, path, english, member: true);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        var heading = page.GetByRole(AriaRole.Heading, new() { Name = Text("多重要素驗證方式", "Multifactor authentication methods"), Exact = true });
        var panel = heading.Locator("..");
        var notice = panel.Locator(":scope > p[role=status]");
        var refresh = panel.GetByRole(AriaRole.Button, new() { Name = Text("重新讀取驗證狀態", "Refresh authentication status"), Exact = true });
        await Expect(notice).ToHaveTextAsync(Text("無法確認目前帳號的驗證狀態。請重新讀取。",
            "The current account's authentication status could not be confirmed. Try refreshing."));
        await Expect(panel.Locator("dl")).ToHaveCountAsync(0);
        await Expect(panel.GetByRole(AriaRole.Button)).ToHaveCountAsync(1);
        await refresh.FocusAsync();
        await refresh.PressAsync("Enter");
        await Expect(notice).ToHaveTextAsync(Text("已更新驗證狀態。", "Authentication status updated."));
        await Expect(refresh).ToBeFocusedAsync();
        await Expect(panel.Locator(":scope > dl dt")).ToHaveTextAsync(english
            ? ["Authenticator app (TOTP)", "Passkey or security key (WebAuthn)"]
            : ["驗證器應用程式（TOTP）", "通行金鑰或安全金鑰（WebAuthn）"]);
        await Expect(panel.Locator(":scope > dl dd")).ToHaveTextAsync(english ? ["Enabled", "Not enabled"] : ["已啟用", "未啟用"]);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));

        string Text(string zh, string en) => english ? en : zh;
    }
}
