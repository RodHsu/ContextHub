using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Passkey_sign_in_recovers_from_failure_and_submits_only_the_ceremony(
        bool externalDestination, bool authenticatorUnavailable)
    {
        const string optionsPath = "/account/login/passkey/options";
        const string completePath = "/account/login/passkey/complete";
        const string requestedReturnUrl = "/account/tokens";
        const string normalizedDestination = "/graph?source=passkey";
        const string externalUrl = "//outside.invalid/passkey";
        var challenge = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var ceremonyId = Guid.NewGuid();

        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("passkey-sign-in", 390, 844));
        var page = await context.NewPageAsync();
        var baseUri = new UriBuilder(_fixture.BaseUri) { Host = "localhost" }.Uri;
        var loginUri = new Uri(baseUri, $"/login?returnUrl={Uri.EscapeDataString(requestedReturnUrl)}");
        await page.GotoAsync(loginUri.ToString());

        var session = await context.NewCDPSessionAsync(page);
        try
        {
            await session.SendAsync("WebAuthn.enable");
            await session.SendAsync("WebAuthn.addVirtualAuthenticator", new()
            {
                ["options"] = new
                {
                    protocol = "ctap2",
                    transport = "internal",
                    hasResidentKey = true,
                    hasUserVerification = true,
                    automaticPresenceSimulation = true,
                    isUserVerified = true
                }
            });
            var credentialId = await page.EvaluateAsync<string>("""
                async () => {
                    const credential = await navigator.credentials.create({ publicKey: {
                        challenge: crypto.getRandomValues(new Uint8Array(32)),
                        rp: { id: 'localhost', name: 'ContextHub browser fixture' },
                        user: { id: crypto.getRandomValues(new Uint8Array(32)), name: 'fixture-member', displayName: 'Fixture member' },
                        pubKeyCredParams: [{ type: 'public-key', alg: -7 }],
                        authenticatorSelection: { residentKey: 'required', userVerification: 'required' },
                        attestation: 'none', timeout: 15000
                    }});
                    return credential.id;
                }
                """);

            var form = page.Locator("form[action='/account/login']");
            var passwordSubmit = form.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true });
            var password = form.Locator("input[name='Password']");
            var username = form.Locator("input[name='Username']");
            var csrfToken = await form.Locator("input[name='__RequestVerificationToken']").InputValueAsync();
            Assert.False(string.IsNullOrWhiteSpace(csrfToken));
            await Expect(passwordSubmit).ToBeEnabledAsync();
            await username.FillAsync("fixture-name-to-omit");
            await password.FillAsync("fixture-password-to-omit");

            // The shared browser host runs without the HTTPS and database gates of primary passkey login.
            // Use the production module on the real SSR form while supplying the gated DOM for this client test.
            await page.EvaluateAsync("""
                async () => {
                    const form = document.querySelector('form[action="/account/login"]');
                    if (!form.querySelector('[data-passkey-login]')) {
                        form.insertAdjacentHTML('beforeend', `<div hidden data-passkey-login
                            data-message-opening="正在開啟通行金鑰驗證。"
                            data-message-completing="正在完成登入。"
                            data-message-failed="無法使用通行金鑰登入。請重試或使用帳號密碼。">
                            <button type="button" data-passkey-login-button>使用通行金鑰登入</button>
                            <p role="status" data-passkey-login-status></p>
                        </div>`);
                        await import('/dashboard-passkey-signin.js');
                    }
                }
                """);

            var optionsIssued = 0;
            if (authenticatorUnavailable)
            {
                await page.EvaluateAsync("""
                    () => {
                        const credentials = navigator.credentials;
                        const get = credentials.get.bind(credentials);
                        credentials.get = request => {
                            credentials.get = get;
                            return Promise.reject(new DOMException('No eligible authenticator in this attempt.', 'NotAllowedError'));
                        };
                    }
                    """);
            }

            await page.RouteAsync(new Uri(baseUri, optionsPath).ToString(), route =>
            {
                var firstAttempt = Interlocked.Increment(ref optionsIssued) == 1;
                return FulfillPasskeySignInJsonAsync(route, new
                {
                    ceremonyId,
                    expiresAt = DateTimeOffset.UtcNow.AddMinutes(firstAttempt && !authenticatorUnavailable ? -1 : 1),
                    options = new { challenge, rpId = "localhost", allowCredentials = Array.Empty<object>(), userVerification = "required" }
                });
            });
            var completions = 0;
            await page.RouteAsync(new Uri(baseUri, completePath).ToString(), route =>
            {
                Interlocked.Increment(ref completions);
                return FulfillPasskeySignInJsonAsync(route, new { returnUrl = externalDestination ? externalUrl : $"/account/..{normalizedDestination}" });
            });
            await page.RouteAsync(new Uri(baseUri, normalizedDestination).ToString(), route => route.FulfillAsync(new()
            {
                ContentType = "text/html",
                Body = "<title>Local sign-in destination</title><h1>Local sign-in destination</h1>"
            }));
            var attemptedExternalNavigation = false;
            await page.RouteAsync(new Uri(baseUri, externalUrl).ToString(), route =>
            {
                attemptedExternalNavigation = true;
                return route.AbortAsync();
            });

            var passkeyButton = form.GetByRole(AriaRole.Button, new() { Name = "使用通行金鑰登入", Exact = true });
            await passkeyButton.ClickAsync();
            await Expect(form.GetByRole(AriaRole.Status)).ToContainTextAsync("無法使用通行金鑰登入");
            await Expect(passkeyButton).ToBeEnabledAsync();
            await Expect(passwordSubmit).ToBeEnabledAsync();
            Assert.Equal(0, Volatile.Read(ref completions));

            var optionsRequestTask = page.WaitForRequestAsync(request => new Uri(request.Url).AbsolutePath == optionsPath);
            var completeRequestTask = page.WaitForRequestAsync(request => new Uri(request.Url).AbsolutePath == completePath);
            await passkeyButton.ClickAsync();

            var optionsRequest = await optionsRequestTask;
            var completeRequest = await completeRequestTask;
            Assert.Equal("POST", optionsRequest.Method);
            Assert.Equal("POST", completeRequest.Method);
            Assert.Equal(csrfToken, await optionsRequest.HeaderValueAsync("RequestVerificationToken"));
            Assert.Equal(csrfToken, await completeRequest.HeaderValueAsync("RequestVerificationToken"));

            using var optionsBody = JsonDocument.Parse(optionsRequest.PostData!);
            var returnUrl = Assert.Single(optionsBody.RootElement.EnumerateObject());
            Assert.Equal("returnUrl", returnUrl.Name);
            Assert.Equal(requestedReturnUrl, returnUrl.Value.GetString());

            using var completeBody = JsonDocument.Parse(completeRequest.PostData!);
            Assert.Equal(2, completeBody.RootElement.EnumerateObject().Count());
            Assert.Equal(ceremonyId, completeBody.RootElement.GetProperty("ceremonyId").GetGuid());
            var credential = completeBody.RootElement.GetProperty("credential");
            Assert.Equal("public-key", credential.GetProperty("type").GetString());
            Assert.Equal(credentialId, credential.GetProperty("id").GetString());
            Assert.Equal(credentialId, credential.GetProperty("rawId").GetString());
            var response = credential.GetProperty("response");
            Assert.NotEmpty(response.GetProperty("signature").GetString()!);
            using var clientData = JsonDocument.Parse(WebEncoders.Base64UrlDecode(response.GetProperty("clientDataJSON").GetString()!));
            Assert.Equal("webauthn.get", clientData.RootElement.GetProperty("type").GetString());
            Assert.Equal(challenge, clientData.RootElement.GetProperty("challenge").GetString());
            Assert.Equal(baseUri.GetLeftPart(UriPartial.Authority), clientData.RootElement.GetProperty("origin").GetString());

            if (externalDestination)
            {
                await Expect(form.GetByRole(AriaRole.Status)).ToContainTextAsync("無法使用通行金鑰登入");
                Assert.Equal(loginUri.ToString(), page.Url);
                await Expect(passwordSubmit).ToBeEnabledAsync();
                await Expect(passkeyButton).ToBeEnabledAsync();
                await Expect(username).ToHaveValueAsync("fixture-name-to-omit");
                await Expect(password).ToHaveValueAsync("fixture-password-to-omit");
            }
            else
            {
                await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Local sign-in destination", Exact = true })).ToBeVisibleAsync();
                Assert.Equal(new Uri(baseUri, normalizedDestination).ToString(), page.Url);
            }

            Assert.False(attemptedExternalNavigation);
            Assert.Equal(2, Volatile.Read(ref optionsIssued));
            Assert.Equal(1, Volatile.Read(ref completions));
        }
        finally
        {
            await session.DetachAsync();
        }
    }

    private static Task FulfillPasskeySignInJsonAsync(IRoute route, object response) => route.FulfillAsync(new()
    {
        ContentType = "application/json",
        Body = JsonSerializer.Serialize(response)
    });
}
