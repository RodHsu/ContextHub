using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Memory.Dashboard.Services;
using Memory.Domain;

namespace Memory.DashboardTests;

public sealed class PersonalWebAuthnClientTransportTests
{
    [Fact]
    public async Task Registration_posts_only_the_expected_fields_under_the_same_cookie_session()
    {
        const string privateFailure = "synthetic-diagnostic-that-must-not-surface";
        var ceremonyId = Guid.NewGuid();
        var account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D")),
            new(DashboardExportAccount.SessionIdClaim, Guid.NewGuid().ToString("D"))
        ], "Synthetic")));
        var options = JsonSerializer.SerializeToElement(new { challenge = "synthetic-challenge" });
        var credential = JsonSerializer.SerializeToElement(new { id = "synthetic-credential" });
        var paths = new List<string>();
        using var handler = new CaptureTransport(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var bound));
            Assert.Equal(account, bound);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequireCookieSessionOption, out var required) && required);

            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            if (path.EndsWith("/start", StringComparison.Ordinal))
            {
                Assert.Equal(new[] { "kind", "password" }, payload.EnumerateObject().Select(x => x.Name).Order());
                Assert.Equal("synthetic-password", payload.GetProperty("password").GetString());
                Assert.Equal((int)WebAuthnCredentialKind.RoamingSecurityKey, payload.GetProperty("kind").GetInt32());
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { ceremonyId, options, expiresAt = DateTimeOffset.UtcNow.AddMinutes(2) })
                };
            }

            Assert.Equal(new[] { "ceremonyId", "credential" }, payload.EnumerateObject().Select(x => x.Name).Order());
            Assert.Equal(ceremonyId, payload.GetProperty("ceremonyId").GetGuid());
            Assert.Equal(credential.GetRawText(), payload.GetProperty("credential").GetRawText());
            return new(HttpStatusCode.ServiceUnavailable)
            {
                ReasonPhrase = privateFailure,
                Content = JsonContent.Create(new { diagnostic = privateFailure })
            };
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://personal-mfa.test") };
        var client = new ContextHubApiClient(http);
        var created = await client.StartPersonalWebAuthnAsync("synthetic-password", WebAuthnCredentialKind.RoamingSecurityKey, account, default);
        Assert.Equal(ceremonyId, created.CeremonyId);
        Assert.Equal(options.GetRawText(), created.Options.GetRawText());

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.CompletePersonalWebAuthnAsync(ceremonyId, credential, account, default));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.DoesNotContain(privateFailure, error.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "/api/step-up/mfa/personal/webauthn/start", "/api/step-up/mfa/personal/webauthn/complete" }, paths);
    }

    [Fact]
    public async Task Totp_enrollment_rejection_does_not_fall_back_to_password_or_repeat_submission()
    {
        var account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D")),
            new(DashboardExportAccount.SessionIdClaim, Guid.NewGuid().ToString("D"))
        ], "Synthetic")));
        var requests = new List<string>();
        using var handler = new CaptureTransport(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            requests.Add(request.RequestUri!.AbsolutePath);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var bound));
            Assert.Equal(account, bound);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequireCookieSessionOption, out var required) && required);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(new[] { "code", "kind" }, payload.EnumerateObject().Select(x => x.Name).Order());
            Assert.Equal("012345", payload.GetProperty("code").GetString());
            Assert.Equal((int)WebAuthnCredentialKind.Passkey, payload.GetProperty("kind").GetInt32());
            return new(HttpStatusCode.Forbidden);
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://personal-mfa.test") };
        var client = new ContextHubApiClient(http);

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.StartPersonalWebAuthnWithTotpAsync("012345", WebAuthnCredentialKind.Passkey, account, default));

        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Equal("/api/step-up/mfa/personal/webauthn/start-with-totp", Assert.Single(requests));
    }

    [Fact]
    public async Task Recovery_code_rotation_keeps_the_cookie_binding_and_never_repeats_an_unknown_completion()
    {
        var ceremonyId = Guid.NewGuid();
        var account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D")),
            new(DashboardExportAccount.SessionIdClaim, Guid.NewGuid().ToString("D"))
        ], "Synthetic")));
        var requestOptions = JsonSerializer.SerializeToElement(new { challenge = "synthetic-challenge" });
        var credential = JsonSerializer.SerializeToElement(new { id = "synthetic-credential" });
        var paths = new List<string>();
        using var handler = new CaptureTransport(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var bound));
            Assert.Equal(account, bound);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequireCookieSessionOption, out var required) && required);
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            if (path.EndsWith("/start", StringComparison.Ordinal))
            {
                Assert.Empty(payload.EnumerateObject());
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { ceremonyId, options = requestOptions, expiresAt = DateTimeOffset.UtcNow.AddMinutes(2) })
                };
            }

            Assert.Equal(new[] { "ceremonyId", "credential" }, payload.EnumerateObject().Select(x => x.Name).Order());
            Assert.Equal(ceremonyId, payload.GetProperty("ceremonyId").GetGuid());
            Assert.Equal(credential.GetRawText(), payload.GetProperty("credential").GetRawText());
            return new(HttpStatusCode.ServiceUnavailable);
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://personal-mfa.test") };
        var client = new ContextHubApiClient(http);

        var options = await client.StartPersonalRecoveryCodeRotationAsync(account, default);
        Assert.Equal(ceremonyId, options.CeremonyId);

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.CompletePersonalRecoveryCodeRotationAsync(ceremonyId, credential, account, default));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(new[] { "/api/step-up/mfa/personal/recovery-codes/start", "/api/step-up/mfa/personal/recovery-codes/complete" }, paths);
    }

    private sealed class CaptureTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }
}
