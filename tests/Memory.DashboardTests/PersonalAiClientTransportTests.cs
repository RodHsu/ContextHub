using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Memory.Application;
using Memory.Dashboard.Services;
using Op = Memory.Dashboard.Services.PersonalAiOperation;

namespace Memory.DashboardTests;

public sealed class PersonalAiClientTransportTests
{
    private static DashboardExportAccount Account(bool session = true)
    {
        var claims = new List<Claim>
        {
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D"))
        };
        if (session) claims.Add(new(DashboardExportAccount.SessionIdClaim, Guid.NewGuid().ToString("D")));
        return DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")));
    }

    [Theory]
    [InlineData(Op.Read, "")]
    [InlineData(Op.Save, "/save")]
    [InlineData(Op.Test, "/test")]
    [InlineData(Op.Preview, "/preview")]
    [InlineData(Op.Run, "/run")]
    [InlineData(Op.Pause, "/pause")]
    [InlineData(Op.Revoke, "/revoke")]
    [InlineData(Op.Approve, "/proposals/{0}/approve")]
    [InlineData(Op.Reject, "/proposals/{0}/reject")]
    [InlineData(Op.Restore, "/proposals/{0}/restore")]
    public async Task Operations_use_current_session_and_only_send_key_to_save_or_test(Op operation, string path)
    {
        var account = Account();
        var proposal = Guid.NewGuid();
        var command = new PersonalAiCommand(19, Guid.NewGuid());
        using var handler = new Handler(async (message, ct) =>
        {
            Assert.Equal(operation == Op.Read ? HttpMethod.Get : HttpMethod.Post, message.Method);
            Assert.Equal("/api/personal-ai" + string.Format(path, proposal), message.RequestUri!.PathAndQuery);
            Assert.True(message.Options.TryGetValue(DashboardExportAccount.RequestOption, out var scope));
            Assert.Equal(account, scope);
            Assert.True(message.Options.TryGetValue(DashboardExportAccount.RequireCookieSessionOption, out var bound) && bound);
            if (message.Content is { } content)
            {
                var json = await content.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal(operation is Op.Test or Op.Save, json.ToString().Contains("synthetic-key", StringComparison.Ordinal));
                Assert.DoesNotContain(account.UserId.ToString(), json.ToString());
                Assert.DoesNotContain(account.TenantId.ToString(), json.ToString());
                if (operation is not (Op.Save or Op.Preview or Op.Test))
                    Assert.Equal(command, json.Deserialize<PersonalAiCommand>(JsonSerializerOptions.Web));
            }
            else Assert.Equal(Op.Read, operation);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PersonalAiState(new(), [], [], [])) };
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        await client.PersonalAiAsync(operation, account, default, new(new(), "synthetic-key"), command, proposal);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Only_known_provider_status_is_returned_without_details()
    {
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = JsonContent.Create(new { error = "key_rejected", reason = "private-value" })
        }));
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        var failure = await Assert.ThrowsAsync<PersonalAiException>(() => client.PersonalAiAsync(Op.Test, Account(), default, new(new(), "private-value")));
        Assert.Equal("key_rejected", failure.Message);
        Assert.DoesNotContain("private-value", failure.ToString());
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Requires_session_and_never_discloses_unknown_failure_or_retries()
    {
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            ReasonPhrase = "private-value",
            Content = JsonContent.Create(new { error = "private-value" })
        }));
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.PersonalAiAsync(Op.Read, Account(false), default));
        await Assert.ThrowsAsync<ArgumentException>(() => client.PersonalAiAsync(Op.Approve, Account(), default, command: new(1, Guid.NewGuid())));
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => client.PersonalAiAsync(Op.Test, Account(), default, new(new(), "private-value")));
        Assert.DoesNotContain("private-value", failure.ToString());
        Assert.Equal(1, handler.Count);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return respond(request, cancellationToken);
        }
    }
}
