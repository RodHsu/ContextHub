using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed class DashboardAuthenticationBrowserTests : IClassFixture<DashboardBrowserFixture>
{
    private readonly DashboardBrowserFixture fixture;

    public DashboardAuthenticationBrowserTests(DashboardBrowserFixture fixture)
    {
        this.fixture = fixture;
        fixture.BindTestClass(DashboardFixtureTestClass.DashboardAuthenticationBrowserTests);
    }

    [Theory]
    [InlineData("chromium")]
    [InlineData("firefox")]
    public async Task Login_Post_Should_Enter_Interactive_Graph_Without_Aborting_A_Login_Circuit(string engine)
    {
        await fixture.EnsureDashboardRunningAsync();
        using var playwright = await Playwright.CreateAsync();
        var browserType = engine == "firefox" ? playwright.Firefox : playwright.Chromium;
        await using var browser = await browserType.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var pageErrors = 0;
        var negotiations = 0;
        var sockets = 0;
        var loginStatus = 0;
        page.PageError += (_, _) => Interlocked.Increment(ref pageErrors);
        page.WebSocket += (_, _) => Interlocked.Increment(ref sockets);
        page.Response += (_, response) =>
        {
            var path = new Uri(response.Url).AbsolutePath;
            if (path == "/_blazor/negotiate") Interlocked.Increment(ref negotiations);
            if (path == "/account/login" && response.Request.Method == "POST") loginStatus = response.Status;
        };

        await page.GotoAsync(new Uri(fixture.BaseUri, "/login?returnUrl=%2Fgraph").ToString());
        await page.WaitForTimeoutAsync(500);
        negotiations.Should().Be(0, "the cookie login page must not create an interactive circuit");
        sockets.Should().Be(0);
        (await page.Locator(".login-form input[name='__RequestVerificationToken']").GetAttributeAsync("value"))
            .Should().NotBeNullOrWhiteSpace();

        await SignInFromGraphLoginAsync(page);

        loginStatus.Should().Be(302);
        negotiations.Should().BeGreaterThan(0, "the protected Graph must retain interactive server rendering");
        sockets.Should().BeGreaterThan(0);
        var timestamp = page.Locator(".page-actions-status time.client-local-time").First;
        var before = await timestamp.GetAttributeAsync("datetime");
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "更新圖譜", Exact = true }).ClickAsync();
        await page.WaitForFunctionAsync(
            "before => document.querySelector('.page-actions-status time.client-local-time')?.getAttribute('datetime') !== before",
            before);
        pageErrors.Should().Be(0, "login and the subsequent interactive refresh must not emit unhandled browser errors");
    }

    [Fact]
    public Task Brief_Blazor_Transport_Interruption_Should_Resume_The_Same_Authenticated_Graph()
        => AssertGraphRecoversFromTransportInterruptionAsync(waitForApplicationRetry: false);

    [Theory]
    [InlineData(false, 1366, 768)]
    [InlineData(false, 320, 384)]
    [InlineData(true, 390, 844)]
    public Task Extended_Blazor_Transport_Interruption_Should_Retry_Without_Replacing_The_Page(bool english, int width, int height)
        => AssertGraphRecoversFromTransportInterruptionAsync(waitForApplicationRetry: true, english, width, height);

    private async Task AssertGraphRecoversFromTransportInterruptionAsync(bool waitForApplicationRetry, bool english = false, int width = 1366, int height = 768)
    {
        await fixture.EnsureDashboardRunningAsync();
        await using var context = await fixture.CreateContextAsync(new("graph-transport-reconnect", width, height));
        var initialSocket = new TaskCompletionSource<IWebSocketRoute>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementSocket = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejectedAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applicationRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejectedSocketCloses = new ConcurrentQueue<Task>();
        var rejectedNegotiations = 0;
        var captureGraphSocket = !waitForApplicationRetry;
        var blockTransport = false;
        var transportRestored = false;
        var testGraphUri = new Uri(fixture.BaseUri, "/graph?transportTest=extended");
        if (waitForApplicationRetry)
        {
            await context.RouteAsync(url => url == testGraphUri.AbsoluteUri, async route =>
            {
                var response = await route.FetchAsync();
                var original = await response.TextAsync();
                var html = Regex.Replace(original, """<script\s+src="[^"\r\n]*blazor\.web[^"\r\n]*\.js"[^>]*>""",
                    match => match.Value.Insert(match.Length - 1, " autostart=\"false\""));
                html.Should().NotBe(original, "only this fixture must supply the built-in reconnect options");
                await route.FulfillAsync(new() { Response = response, Body = html });
            });
        }

        await context.RouteAsync(IsBlazorTransport, async route =>
        {
            if (!Volatile.Read(ref blockTransport))
            {
                await route.ContinueAsync();
                return;
            }

            await route.AbortAsync();
            rejectedAttempt.TrySetResult();
            if (new Uri(route.Request.Url).AbsolutePath == "/_blazor/negotiate" && Interlocked.Increment(ref rejectedNegotiations) >= 3)
                applicationRetry.TrySetResult();
        });
        await context.RouteWebSocketAsync(IsBlazorTransport, socket =>
        {
            if (Volatile.Read(ref blockTransport))
            {
                rejectedSocketCloses.Enqueue(socket.CloseAsync());
                rejectedAttempt.TrySetResult();
                return;
            }

            socket.ConnectToServer();
            if (Volatile.Read(ref captureGraphSocket) && !initialSocket.TrySetResult(socket) && Volatile.Read(ref transportRestored))
                replacementSocket.TrySetResult();
        });

        var page = await context.NewPageAsync();
        var loginPosts = 0;
        page.Request += (_, request) =>
        {
            if (request.Method == "POST" && new Uri(request.Url).AbsolutePath == "/account/login")
                Interlocked.Increment(ref loginPosts);
        };
        await OpenGraphThroughLoginAsync(page);
        if (english)
        {
            await page.GotoAsync(new Uri(fixture.BaseUri, "/preferences").ToString());
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator(".page-viewport")).ToHaveAttributeAsync("lang", "en");
        }
        if (waitForApplicationRetry)
        {
            Volatile.Write(ref captureGraphSocket, true);
            await page.GotoAsync(testGraphUri.ToString());
            await page.EvaluateAsync("""
                () => Blazor.start({ circuit: { reconnectionOptions: { maxRetries: 1, retryIntervalMilliseconds: 0 } } })
                """);
            await WaitForInteractiveShellAsync(page);
        }

        var socket = await initialSocket.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var expand = page.GetByRole(AriaRole.Button, new() { Name = english ? "Full screen" : "全螢幕", Exact = true });
        await expand.ClickAsync();
        var collapse = page.GetByRole(AriaRole.Button, new() { Name = english ? "Collapse graph" : "收合圖表", Exact = true });
        await Expect(collapse).ToBeVisibleAsync();
        var timeOrigin = await page.EvaluateAsync<double>("performance.timeOrigin");

        var reconnectDialog = page.Locator("#components-reconnect-modal");
        Volatile.Write(ref blockTransport, true);
        try
        {
            // Let the real open socket close so the framework enters its own reconnection flow.
            await socket.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Expect(reconnectDialog).ToBeVisibleAsync(new() { Timeout = 15_000 });
            await Expect(reconnectDialog.GetByRole(AriaRole.Heading)).ToHaveTextAsync(english ? "Dashboard connection interrupted" : "Dashboard 連線中斷");
            await rejectedAttempt.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (waitForApplicationRetry)
            {
                await Expect(reconnectDialog).ToHaveClassAsync(new Regex("components-reconnect-failed"), new() { Timeout = 15_000 });
                var retry = reconnectDialog.GetByRole(AriaRole.Button, new() { Name = english ? "Retry" : "重試", Exact = true });
                await Expect(retry).ToBeEnabledAsync();
                await Expect(reconnectDialog).ToHaveAccessibleNameAsync(english ? "Dashboard connection interrupted" : "Dashboard 連線中斷");
                Assert.True(await reconnectDialog.EvaluateAsync<bool>("element => element.scrollWidth <= element.clientWidth + 1"));
                await retry.FocusAsync();
                await Expect(retry).ToBeFocusedAsync();
                await Expect(retry).ToBeInViewportAsync();
                Directory.CreateDirectory(fixture.ArtifactDirectory);
                await page.ScreenshotAsync(new()
                {
                    Path = Path.Combine(fixture.ArtifactDirectory, $"reconnect-{width}-{(english ? "en" : "zh-Hant")}.png")
                });
                // The real framework attempt, the immediate application attempt, and the application timer all hit the gated transport.
                await applicationRetry.Task.WaitAsync(TimeSpan.FromSeconds(15));
                (await page.EvaluateAsync<double>("performance.timeOrigin")).Should().Be(timeOrigin);
            }
        }
        finally
        {
            Volatile.Write(ref transportRestored, true);
            Volatile.Write(ref blockTransport, false);
            await Task.WhenAll(rejectedSocketCloses).WaitAsync(TimeSpan.FromSeconds(10));
        }

        await replacementSocket.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Expect(reconnectDialog).ToBeHiddenAsync(new() { Timeout = 20_000 });
        (await page.EvaluateAsync<double>("performance.timeOrigin")).Should().Be(timeOrigin);
        new Uri(page.Url).AbsolutePath.Should().Be("/graph");
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(page.Locator(".graph-canvas-panel-expanded")).ToBeVisibleAsync();
        await collapse.ClickAsync();
        await Expect(expand).ToBeVisibleAsync();
        Volatile.Read(ref loginPosts).Should().Be(1);
    }

    [Fact]
    public async Task Dashboard_Restart_With_The_Same_Keys_Should_Recover_An_Open_Authenticated_Graph()
    {
        await fixture.EnsureDashboardRunningAsync();
        await using var context = await fixture.CreateContextAsync(new("graph-authenticated-restart", 1366, 768));
        var loginPosts = 0;
        var loginNavigations = 0;
        context.Request += (_, request) =>
        {
            var path = new Uri(request.Url).AbsolutePath;
            if (request.Method == "POST" && path == "/account/login")
                Interlocked.Increment(ref loginPosts);
            if (request.IsNavigationRequest && path == "/login")
                Interlocked.Increment(ref loginNavigations);
        };
        var page = await context.NewPageAsync();
        var initialSocket = new TaskCompletionSource<IWebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialSocketClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.WebSocket += (_, socket) =>
        {
            if (IsBlazorTransport(socket.Url) && initialSocket.TrySetResult(socket))
                socket.Close += (_, _) => initialSocketClosed.TrySetResult();
        };
        await OpenGraphThroughLoginAsync(page);
        await initialSocket.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var originalCookie = await ReadDashboardCookieAsync();
        await AssertSessionAcceptedAsync();
        var originalDocument = await page.EvaluateAsync<double>("performance.timeOrigin");

        await page.RunAndWaitForResponseAsync(fixture.RestartOwnedDashboardAsync,
            response => response.Status == 200 && response.Request.IsNavigationRequest &&
                response.Request.ResourceType == "document" && new Uri(response.Url).AbsolutePath == "/graph",
            new() { Timeout = 45_000 });

        await initialSocketClosed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.WaitForFunctionAsync("original => performance.timeOrigin > original", originalDocument);
        await WaitForInteractiveShellAsync(page);
        var retainedCookie = await ReadDashboardCookieAsync();
        string.Equals(retainedCookie, originalCookie, StringComparison.Ordinal).Should().BeTrue("the browser kept the original cookie");
        await AssertSessionAcceptedAsync();
        new Uri(page.Url).AbsolutePath.Should().Be("/graph");
        await page.GetByRole(AriaRole.Button, new() { Name = "全螢幕", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "收合圖表", Exact = true })).ToBeVisibleAsync();
        Volatile.Read(ref loginPosts).Should().Be(1);
        Volatile.Read(ref loginNavigations).Should().Be(1);

        async Task<string> ReadDashboardCookieAsync()
        {
            var cookies = await context.CookiesAsync([fixture.BaseUri.AbsoluteUri]);
            return cookies.Single(cookie => cookie.Name == "contexthub.dashboard").Value;
        }

        async Task AssertSessionAcceptedAsync()
        {
            var response = await context.APIRequest.GetAsync(new Uri(fixture.BaseUri, "/account/session/refresh").ToString(),
                new() { MaxRedirects = 0 });
            response.Status.Should().Be(204, "this exact browser session should be accepted without a redirect to login");
        }
    }

    private static bool IsBlazorTransport(string url)
    {
        var path = new Uri(url).AbsolutePath;
        return path == "/_blazor" || path.StartsWith("/_blazor/", StringComparison.Ordinal);
    }

    private async Task OpenGraphThroughLoginAsync(IPage page)
    {
        await page.GotoAsync(new Uri(fixture.BaseUri, "/login?returnUrl=%2Fgraph").ToString());
        await SignInFromGraphLoginAsync(page);
    }

    private static async Task SignInFromGraphLoginAsync(IPage page)
    {
        await page.Locator("input[name='Username']").FillAsync("admin");
        await page.Locator("input[name='Password']").FillAsync("ContextHub!123");
        await Task.WhenAll(
            page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/graph", new PageWaitForURLOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded
            }),
            page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "登入", Exact = true }).ClickAsync());
        await WaitForInteractiveShellAsync(page);
    }

    private static Task WaitForInteractiveShellAsync(IPage page)
        => page.Locator(".dashboard-shell[data-dashboard-interactive='true']")
            .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
}
