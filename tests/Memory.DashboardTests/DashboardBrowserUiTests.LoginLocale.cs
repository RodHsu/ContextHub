using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> LoginLocaleViewports =>
        DomainLoadViewportCases.Append((Width: 375, Height: 812, English: false))
            .Select(viewport => new object[] { viewport.Width, viewport.Height });

    [Theory]
    [MemberData(nameof(LoginLocaleViewports))]
    public async Task Login_language_switch_is_available_before_sign_in_and_persists_after_reload(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("login-locale", width, height));
        var page = await context.NewPageAsync();
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/login?returnUrl=%2Fmemories").ToString());
        var form = page.Locator(".login-form");

        try
        {
            await VerifyLanguageAsync(english: false);
            await CaptureAsync("default");
        }
        catch
        {
            await CaptureAsync("baseline-failure");
            throw;
        }

        await SwitchLanguageAsync("English", "en");
        await VerifyLanguageAsync(english: true);
        await page.ReloadAsync();
        await VerifyLanguageAsync(english: true);

        await form.GetByLabel("Username", new() { Exact = true }).FillAsync("synthetic-invalid-user");
        await form.GetByLabel("Password", new() { Exact = true }).FillAsync("synthetic-invalid-password");
        var signIn = form.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true });
        await signIn.FocusAsync();
        await signIn.PressAsync("Enter");
        await VerifyErrorAsync(english: true);
        await CaptureAsync("english-invalid");

        await SwitchLanguageAsync("中文（繁體）", "zh-Hant");
        await VerifyLanguageAsync(english: false);
        await VerifyErrorAsync(english: false);
        await CaptureAsync("traditional-chinese-invalid");
        await page.ReloadAsync();
        await VerifyLanguageAsync(english: false);
        await VerifyErrorAsync(english: false);

        // Retry using only the browser fixture account, on the same static form and its original legal return URL.
        await form.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await form.GetByLabel("密碼", new() { Exact = true }).FillAsync("ContextHub!123");
        await form.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(_fixture.BaseUri, "/memories").ToString());
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "zh-Hant");

        async Task VerifyLanguageAsync(bool english)
        {
            var scene = page.Locator(".login-scene");
            var expected = english ? "en" : "zh-Hant";
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", expected);
            await Expect(scene).ToHaveAttributeAsync("lang", expected);
            await Expect(scene.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync(
                english ? "Sign in to ContextHub" : "登入 ContextHub");
            await Expect(scene.GetByLabel(english ? "Tenant identifier (optional)" : "租戶識別碼（選填）")).ToBeVisibleAsync();
            await Expect(scene.GetByLabel(english ? "Username" : "帳號", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(scene.GetByLabel(english ? "Password" : "密碼", new() { Exact = true })).ToBeVisibleAsync();
            var button = scene.GetByRole(AriaRole.Button, new() { Name = english ? "中文（繁體）" : "English", Exact = true });
            await Expect(button).ToBeVisibleAsync(new() { Timeout = 3_000 });
            await Expect(button).ToHaveAttributeAsync("lang", english ? "zh-Hant" : "en");
            await Expect(scene.Locator(".login-form [name=ReturnUrl]")).ToHaveValueAsync("/memories");
            await Expect(scene.Locator(".login-card-eyebrow")).ToHaveTextAsync(english ? "Secure console" : "安全登入");
            await Expect(scene.Locator(".login-footer")).ToContainTextAsync(english ? "ContextHub Dashboard" : "ContextHub 管理主控台");
            await Expect(scene.Locator(".login-chip").First).ToHaveTextAsync(english ? "Memory" : "記憶資料");
            var overflow = await page.Locator("html, .login-shell, .login-scene, .login-form").EvaluateAllAsync<int[]>(
                "elements => elements.map(element => element.scrollWidth - element.clientWidth)");
            overflow.Should().OnlyContain(value => value >= 0 && value <= 1);
            (await page.EvaluateAsync<int>("() => [...document.images].filter(image => image.getClientRects().length && image.complete && !image.naturalWidth).length"))
                .Should().Be(0);
        }

        async Task SwitchLanguageAsync(string label, string language)
        {
            var languageButton = page.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
            // Start at the previous login action and use native Tab/focus scrolling, not a scripted scroll.
            await form.Locator("button:visible").Last.FocusAsync();
            await page.Keyboard.PressAsync("Tab");
            await Expect(languageButton).ToBeFocusedAsync();
            await Expect(languageButton).ToBeInViewportAsync(new() { Ratio = 1 });
            var endGap = await languageButton.EvaluateAsync<double>("button => innerHeight - button.getBoundingClientRect().bottom");
            Assert.True(endGap >= 4, $"The viewport must leave room for the login language button focus outline (got {endGap}px).");
            if (width == 375)
            {
                var gapReceipt = await languageButton.EvaluateAsync<string>(
                    """
                    button => {
                        const rect = button.getBoundingClientRect();
                        return JSON.stringify({ top: rect.top, bottom: rect.bottom, viewportBottom: innerHeight,
                            gap: innerHeight - rect.bottom, scrollY, dpr: devicePixelRatio,
                            margin: getComputedStyle(button).scrollMarginBlockEnd, focused: document.activeElement === button });
                    }
                    """);
                await File.WriteAllTextAsync(Path.Combine(_fixture.ArtifactDirectory, $"login-375-focus-gap-{language}.json"), gapReceipt);
                await CaptureAsync($"focus-gap-{language}");
            }
            (await languageButton.EvaluateAsync<bool>("button => { const box = button.getBoundingClientRect(); return button.contains(document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2)); }"))
                .Should().BeTrue("the language button must remain reachable when displaying an error");
            await languageButton.PressAsync("Enter");
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", language);
        }

        async Task VerifyErrorAsync(bool english)
        {
            var alert = page.GetByRole(AriaRole.Alert);
            await Expect(alert).ToHaveTextAsync(english ? "The username or password is incorrect." : "帳號或密碼不正確。");
            await Expect(form.GetByLabel(english ? "Username" : "帳號", new() { Exact = true })).ToHaveAttributeAsync("aria-describedby", "login-error");
            await Expect(form.GetByLabel(english ? "Password" : "密碼", new() { Exact = true })).ToHaveAttributeAsync("aria-describedby", "login-error");
            (await alert.EvaluateAsync<string>("alert => getComputedStyle(alert).position")).Should().NotBe("fixed");
        }

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"login-locale-{width}-{scene}.png") });
        }
    }
}
