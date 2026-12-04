using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Memory.Dashboard.Services;

namespace Memory.DashboardTests;

public sealed class PersonalTotpClientTransportTests
{
    private const string SyntheticPrivateValue = "synthetic-private-value";
    private static readonly DashboardExportAccount Account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
    [
        new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
        new("contexthub:user_id", Guid.NewGuid().ToString("D")),
        new(DashboardExportAccount.SessionIdClaim, Guid.NewGuid().ToString("D"))
    ], "Synthetic")));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_totp_posts_in_the_current_cookie_scope_and_never_retries_or_surfaces_the_error_body(bool confirm)
    {
        var factorId = Guid.NewGuid();
        using var transport = new CaptureTransport(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/step-up/mfa/personal/totp/" + (confirm ? "confirm" : "start"), request.RequestUri!.AbsolutePath);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account));
            Assert.Equal(Account, account);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequireCookieSessionOption, out var requireSession) && requireSession);

            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            if (confirm)
            {
                Assert.Equal(2, body.EnumerateObject().Count());
                Assert.Equal(factorId, body.GetProperty("factorId").GetGuid());
                Assert.Equal("012345", body.GetProperty("code").GetString());
            }
            else
            {
                Assert.Single(body.EnumerateObject());
                Assert.Equal("synthetic-password", body.GetProperty("password").GetString());
            }

            return new(HttpStatusCode.ServiceUnavailable)
            {
                ReasonPhrase = SyntheticPrivateValue,
                Content = JsonContent.Create(new { diagnostic = SyntheticPrivateValue })
            };
        });
        using var http = new HttpClient(transport) { BaseAddress = new("https://personal-mfa.test") };
        var client = new ContextHubApiClient(http);
        Func<Task> operation = confirm
            ? () => client.ConfirmPersonalTotpAsync(factorId, "012345", Account, default)
            : () => client.StartPersonalTotpAsync("synthetic-password", Account, default);
        var error = await Assert.ThrowsAsync<HttpRequestException>(operation);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.DoesNotContain(SyntheticPrivateValue, error.Message, StringComparison.Ordinal);
        Assert.Equal(1, transport.Calls);
    }

    private sealed class CaptureTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return respond(request, cancellationToken);
        }
    }
}
