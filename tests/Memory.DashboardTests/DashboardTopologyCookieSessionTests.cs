using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Http;

namespace Memory.DashboardTests;

public sealed class DashboardTopologyCookieSessionTests
{
    private const string SessionHeader = "X-ContextHub-Act-As-Dashboard-Session-Id";
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();

    [Fact]
    public async Task Session_bound_call_uses_the_circuit_cookie_without_an_ambient_http_context()
    {
        var session = Guid.NewGuid();
        var account = DashboardExportAccount.Require(CreatePrincipal(session));
        var transport = new CaptureHandler();
        using var client = CreateClient(transport, new HttpContextAccessor());
        using var request = CreateRequest(account, bindSession: true);
        request.Headers.Add(SessionHeader, Guid.NewGuid().ToString("D"));

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Sessions.Should().Equal(session.ToString("D"));
    }

    [Fact]
    public async Task Session_bound_call_rejects_a_replaced_cookie_for_the_same_account()
    {
        var account = DashboardExportAccount.Require(CreatePrincipal(Guid.NewGuid()));
        var transport = new CaptureHandler();
        var context = new DefaultHttpContext { User = CreatePrincipal(Guid.NewGuid()) };
        var accessor = new HttpContextAccessor { HttpContext = context };
        try
        {
            using var client = CreateClient(transport, accessor);
            using var request = CreateRequest(account, bindSession: true);
            var send = () => client.SendAsync(request);

            await send.Should().ThrowAsync<UnauthorizedAccessException>();
            transport.Requests.Should().Be(0);
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    [Fact]
    public async Task Old_cookie_can_read_but_cannot_submit_a_session_bound_request()
    {
        var account = DashboardExportAccount.Require(CreatePrincipal(null));
        var transport = new CaptureHandler();
        using var client = CreateClient(transport, new HttpContextAccessor());
        using var read = CreateRequest(account, bindSession: false);
        read.Headers.Add(SessionHeader, Guid.NewGuid().ToString("D"));
        using var write = CreateRequest(account, bindSession: true);

        using var readResponse = await client.SendAsync(read);
        var send = () => client.SendAsync(write);

        readResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        await send.Should().ThrowAsync<UnauthorizedAccessException>();
        transport.Requests.Should().Be(1);
        transport.Sessions.Should().BeEmpty();
    }

    private ClaimsPrincipal CreatePrincipal(Guid? session)
    {
        var identity = new ClaimsIdentity(
        [
            new("contexthub:tenant_id", _tenantId.ToString("D")),
            new("contexthub:user_id", _userId.ToString("D"))
        ], authenticationType: "Cookies");
        if (session.HasValue)
            identity.AddClaim(new(DashboardExportAccount.SessionIdClaim, session.Value.ToString("D")));
        return new(identity);
    }

    private static HttpClient CreateClient(CaptureHandler capture, IHttpContextAccessor accessor)
        => new(new DashboardActAsDelegatingHandler(accessor) { InnerHandler = capture });

    private static HttpRequestMessage CreateRequest(DashboardExportAccount account, bool bindSession)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://contexthub.example.test/api");
        request.Options.Set(DashboardExportAccount.RequestOption, account);
        request.Options.Set(DashboardExportAccount.RequireCookieSessionOption, bindSession);
        return request;
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        internal string[] Sessions { get; private set; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Sessions = request.Headers.TryGetValues(SessionHeader, out var values) ? values.ToArray() : [];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
