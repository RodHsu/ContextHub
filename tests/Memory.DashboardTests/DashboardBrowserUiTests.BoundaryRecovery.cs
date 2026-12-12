using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> BoundaryRecoveryViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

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
        await CaptureAsync(member, "member-denied");
        await FollowAsync(member.GetByRole(AriaRole.Link, new() { Name = Label("管理我的 Token", "Manage my tokens"), Exact = true }), member, "/account/tokens");

        var missing = await member.GotoAsync(new Uri(_fixture.BaseUri, "/memories/phase2-absent").ToString());
        Assert.Equal(404, missing?.Status);
        await Expect(member.GetByRole(AriaRole.Heading, new() { Name = Label("找不到頁面", "Page not found"), Exact = true })).ToBeVisibleAsync();
        await Expect(member.Locator("main").GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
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
