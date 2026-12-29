using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> BoundaryRecoveryViewports =>
        from viewport in DomainLoadViewportCases.Append((Width: 375, Height: 812, English: false))
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(LoginLocaleViewports))]
    public async Task Not_found_and_denied_pages_can_switch_language_without_changing_access(int width, int height)
    {
        await using var context = await _fixture.CreateContextAsync(new("boundary-locale", width, height));
        var member = await context.NewPageAsync();
        await OpenInventoryLoadAsync(member, "/preferences", english: false, member: true);
        const string missing = "/memories/phase2-absent?view=details";
        var missingUrl = new Uri(_fixture.BaseUri, missing).ToString();
        Assert.Equal(404, (await member.GotoAsync(missingUrl))?.Status);
        try
        {
            await SwitchAsync(member, "English", "en", missing, 404);
        }
        catch
        {
            await CaptureAsync(member, "missing-switch-baseline");
            throw;
        }
        await Expect(member.GetByRole(AriaRole.Heading, new() { Name = "Page not found", Exact = true })).ToBeVisibleAsync();
        await CaptureAsync(member, "member-missing-en");
        Assert.Equal(404, (await member.ReloadAsync())?.Status);
        await Expect(member.Locator("html")).ToHaveAttributeAsync("lang", "en");

        var denied = await member.GotoAsync(new Uri(_fixture.BaseUri, "/monitoring").ToString());
        Assert.Equal(302, (await denied!.Request.RedirectedFrom!.ResponseAsync())?.Status);
        await Expect(member.GetByRole(AriaRole.Heading, new() { Name = "Access denied", Exact = true })).ToBeVisibleAsync();
        // Wait for the interactive shell's initial navigation focus before moving keyboard focus within the page.
        await Expect(member.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        await SwitchAsync(member, "中文（繁體）", "zh-Hant", "/forbidden", 200);
        await Expect(member.GetByRole(AriaRole.Heading, new() { Name = "無權限", Exact = true })).ToBeVisibleAsync();
        (await member.Locator(".forbidden-page-body .panel").EvaluateAsync<bool>(
            "panel => panel.getBoundingClientRect().bottom >= panel.querySelector('.settings-button-row').getBoundingClientRect().bottom"))
            .Should().BeTrue();
        await CaptureAsync(member, "member-denied-zh");

        await context.ClearCookiesAsync(new() { Name = "contexthub.dashboard" });
        var anonymous = await context.NewPageAsync();
        const string disabled = "/account/invitations/redeem";
        Assert.Equal(404, (await anonymous.GotoAsync(new Uri(_fixture.BaseUri, disabled).ToString()))?.Status);
        await SwitchAsync(anonymous, "English", "en", disabled, 404);
        var signIn = anonymous.GetByRole(AriaRole.Link, new() { Name = "Go to sign in", Exact = true });
        await Expect(signIn).ToBeVisibleAsync();
        await Expect(anonymous.GetByRole(AriaRole.Link, new() { Name = "Open memories", Exact = true })).ToHaveCountAsync(0);
        await CaptureAsync(anonymous, "anonymous-missing-en");
        await signIn.PressAsync("Enter");
        await Expect(anonymous.Locator("html")).ToHaveAttributeAsync("lang", "en");
        await Expect(anonymous.Locator(".login-scene")).ToBeVisibleAsync();

        async Task SwitchAsync(IPage page, string name, string lang, string route, int status)
        {
            var button = page.Locator("main").GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
            await Expect(button).ToBeVisibleAsync(new() { Timeout = 3_000 });
            await Expect(button).ToHaveAttributeAsync("lang", lang);
            await button.FocusAsync();
            await Expect(button).ToBeFocusedAsync();
            await Expect(button).ToBeInViewportAsync(new() { Ratio = 1 });
            (await button.EvaluateAsync<bool>("button => { const box = button.getBoundingClientRect(); return button.contains(document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2)); }"))
                .Should().BeTrue();
            var response = await page.RunAndWaitForResponseAsync(() => button.PressAsync("Enter"),
                response => response.Request.Method == "GET" && response.Url == new Uri(_fixture.BaseUri, route).ToString());
            response.Status.Should().Be(status);
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", lang);
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
        }

        async Task CaptureAsync(IPage page, string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"boundary-locale-{width}-{scene}.png") });
        }
    }

    [Theory]
    [MemberData(nameof(BoundaryRecoveryViewports))]
    public async Task Dashboard_error_routes_preserve_status_and_return_users_to_an_accessible_page(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("boundary-recovery", width, height));
        var member = await context.NewPageAsync();
        await OpenInventoryLoadAsync(member, "/preferences", english, member: true);
        await VerifyServerErrorAsync(member, memberAccount: true);

        var denied = await member.GotoAsync(new Uri(_fixture.BaseUri, "/monitoring").ToString());
        Assert.Equal(302, (await denied!.Request.RedirectedFrom!.ResponseAsync())?.Status);
        await Expect(member.GetByRole(AriaRole.Heading, new() { Name = Label("無權限", "Access denied"), Exact = true })).ToBeVisibleAsync();
        Assert.Equal(200, (await member.ReloadAsync())?.Status);
        await Expect(member).ToHaveURLAsync(new Uri(_fixture.BaseUri, "/forbidden").ToString());
        await Expect(member.Locator("html")).ToHaveAttributeAsync("lang", Label("zh-Hant", "en"));
        await Expect(member.GetByRole(AriaRole.Heading, new() { Name = Label("無權限", "Access denied"), Exact = true })).ToBeVisibleAsync();
        await CaptureAsync(member, "member-denied");
        await FollowAsync(member.GetByRole(AriaRole.Link, new() { Name = Label("管理我的權杖", "Manage my tokens"), Exact = true }), member, "/account/tokens");

        var missing = await member.GotoAsync(new Uri(_fixture.BaseUri, "/memories/phase2-absent").ToString());
        Assert.Equal(404, missing?.Status);
        await Expect(member.GetByRole(AriaRole.Heading, new() { Name = Label("找不到頁面", "Page not found"), Exact = true })).ToBeVisibleAsync();
        await Expect(member.Locator("main .dashboard-language-switcher").GetByRole(AriaRole.Button)).ToHaveCountAsync(1);
        await Expect(member.Locator(".dashboard-shell")).ToHaveCountAsync(0);
        await CaptureAsync(member, "member-missing");
        await FollowAsync(member.GetByRole(AriaRole.Link, new() { Name = Label("前往記憶資料", "Open memories"), Exact = true }), member, "/memories");

        await using var adminContext = await _fixture.CreateContextAsync(new("boundary-recovery-admin", width, height));
        var admin = await adminContext.NewPageAsync();
        await OpenInventoryLoadAsync(admin, "/preferences", english);
        await VerifyServerErrorAsync(admin, memberAccount: false);
        await Expect(admin.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

        var publicPage = await context.NewPageAsync();
        await context.ClearCookiesAsync(new() { Name = "contexthub.dashboard" });
        var cookies = await context.CookiesAsync();
        Assert.DoesNotContain(cookies, cookie => cookie.Name == "contexthub.dashboard");

        var publicError = await publicPage.GotoAsync(new Uri(_fixture.BaseUri, "/__dashboard-error-fixture").ToString());
        Assert.Equal(500, publicError?.Status);
        Assert.Equal(500, (await publicPage.ReloadAsync())?.Status);
        await Expect(publicPage.Locator("html")).ToHaveAttributeAsync("lang", Label("zh-Hant", "en"));
        await Expect(publicPage.Locator("main")).Not.ToContainTextAsync("SYNTHETIC-DASHBOARD-ERROR-DETAIL");
        await Expect(publicPage.GetByRole(AriaRole.Heading, new() { Name = Label("主控台發生錯誤", "Dashboard error"), Exact = true })).ToBeVisibleAsync();
        await CaptureAsync(publicPage, "anonymous-error");
        await FollowAsync(publicPage.GetByRole(AriaRole.Link, new() { Name = Label("前往登入", "Go to sign in"), Exact = true }), publicPage, "/login");

        var publicMissing = await publicPage.GotoAsync(new Uri(_fixture.BaseUri, "/account/invitations/redeem").ToString());
        Assert.Equal(404, publicMissing?.Status);
        await Expect(publicPage.GetByRole(AriaRole.Heading, new() { Name = Label("找不到頁面", "Page not found"), Exact = true })).ToBeVisibleAsync();
        await CaptureAsync(publicPage, "anonymous-missing");
        await FollowAsync(publicPage.GetByRole(AriaRole.Link, new() { Name = Label("前往登入", "Go to sign in"), Exact = true }), publicPage, "/login");

        string Label(string zh, string en) => english ? en : zh;

        async Task VerifyServerErrorAsync(IPage page, bool memberAccount)
        {
            var response = await page.GotoAsync(new Uri(_fixture.BaseUri, "/__dashboard-error-fixture").ToString());
            await CaptureAsync(page, memberAccount ? "member-error" : "admin-error");
            Assert.Equal(500, response?.Status);
            Assert.Equal(500, (await page.ReloadAsync())?.Status);
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Label("zh-Hant", "en"));
            var panel = page.Locator(".boundary-panel");
            await Expect(page.Locator(".dashboard-shell")).ToHaveCountAsync(0);
            await Expect(page.Locator("main").GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = Label("主控台發生錯誤", "Dashboard error"), Exact = true })).ToBeVisibleAsync();
            await Expect(panel.Locator(".code-block")).ToContainTextAsync(Label("請求識別碼", "Request ID"));
            await Expect(panel).Not.ToContainTextAsync("SYNTHETIC-DASHBOARD-ERROR-DETAIL");
            var monitoring = panel.GetByRole(AriaRole.Link, new() { Name = Label("查看狀態監控", "Open monitoring"), Exact = true });
            if (memberAccount)
            {
                await Expect(monitoring).ToHaveCountAsync(0);
                await FollowAsync(panel.GetByRole(AriaRole.Link, new() { Name = Label("前往記憶資料", "Open memories"), Exact = true }), page, "/memories");
            }
            else
            {
                await FollowAsync(monitoring, page, "/monitoring");
            }
        }

        async Task FollowAsync(ILocator link, IPage page, string path)
        {
            await link.FocusAsync();
            await Expect(link).ToBeFocusedAsync();
            await link.PressAsync("Enter");
            await Expect(page).ToHaveURLAsync(new Uri(_fixture.BaseUri, path).ToString());
            await Expect(page.Locator(path == "/login" ? "main .login-scene" : "main .page-viewport"))
                .ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        }

        async Task CaptureAsync(IPage page, string scene)
        {
            var language = english ? "en" : "zh-Hant";
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"boundary-recovery-{width}-{language}-{scene}.png") });
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
            (await page.EvaluateAsync<int>(
                "() => [...document.images].filter(image => image.getClientRects().length && image.complete && !image.naturalWidth).length")).Should().Be(0);
        }
    }
}
