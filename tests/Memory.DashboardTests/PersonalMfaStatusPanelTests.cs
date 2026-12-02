using System.Net;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class PersonalMfaStatusPanelTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"hasActiveTotp\":true,\"hasActiveWebAuthn\":false}", true)]
    [InlineData(HttpStatusCode.OK, "{\"hasActiveTotp\":false}", false)]
    [InlineData(HttpStatusCode.OK, "{\"hasActiveTotp\":[],\"hasActiveWebAuthn\":false}", false)]
    [InlineData(HttpStatusCode.Unauthorized, "", false)]
    [InlineData(HttpStatusCode.Forbidden, "", false)]
    [InlineData(HttpStatusCode.NotFound, "", false)]
    public async Task Panels_render_confirmed_state_only_when_both_values_are_known(HttpStatusCode code, string response, bool confirmed)
    {
        var actor = new TestAuthenticationStateProvider();
        using var handler = new StatusResponseHandler(code, response);
        var html = await RenderAsync(actor, handler);

        handler.Method.Should().Be(HttpMethod.Get);
        handler.Path.Should().Be("/api/step-up/mfa/status");
        handler.Account.Should().Be(DashboardExportAccount.Require(actor.Principal));
        html.Should().Contain("role=\"status\"");
        if (confirmed)
        {
            html.Should().Contain("TOTP").And.Contain("WebAuthn").And.Contain("已啟用").And.Contain("未啟用");
        }
        else
        {
            html.Should().Contain("無法確認目前帳號的驗證狀態").And.NotContain("<dl").And.NotContain("未啟用");
        }
    }

    [Fact]
    public async Task A_late_response_for_a_different_account_cannot_display_its_values()
    {
        var actor = new TestAuthenticationStateProvider();
        using var handler = new StatusResponseHandler(HttpStatusCode.OK,
            "{\"hasActiveTotp\":true,\"hasActiveWebAuthn\":true}", actor.ChangeAccount);

        var html = await RenderAsync(actor, handler);

        handler.Account.Should().NotBe(DashboardExportAccount.Require(actor.Principal));
        html.Should().Contain("無法確認目前帳號的驗證狀態").And.NotContain("<dl");
    }

    [Fact]
    public async Task A_legacy_login_without_account_claims_cannot_request_factor_status()
    {
        var actor = new TestAuthenticationStateProvider();
        actor.UseLegacyLogin();
        using var handler = new StatusResponseHandler(HttpStatusCode.OK, "{\"hasActiveTotp\":true,\"hasActiveWebAuthn\":true}");

        var html = await RenderAsync(actor, handler);

        handler.Method.Should().BeNull();
        html.Should().Contain("無法確認目前帳號的驗證狀態").And.NotContain("<dl");
    }

    private static async Task<string> RenderAsync(TestAuthenticationStateProvider actor, StatusResponseHandler handler)
    {
        using var http = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(actor)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            WebUtility.HtmlDecode((await renderer.RenderComponentAsync<PersonalMfaStatusPanel>(ParameterView.Empty)).ToHtmlString()));
    }

    private sealed class TestAuthenticationStateProvider : AuthenticationStateProvider
    {
        public ClaimsPrincipal Principal { get; private set; } = CreatePrincipal();

        public void ChangeAccount() => Principal = CreatePrincipal();

        public void UseLegacyLogin() => Principal = new(new ClaimsIdentity([new(ClaimTypes.Name, "test-user")], "test"));

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(Principal));

        private static ClaimsPrincipal CreatePrincipal() => new(new ClaimsIdentity(
            [new("contexthub:tenant_id", Guid.NewGuid().ToString("D")), new("contexthub:user_id", Guid.NewGuid().ToString("D"))], "test"));
    }

    private sealed class StatusResponseHandler(HttpStatusCode status, string body, Action? onLoad = null) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? Path { get; private set; }
        public DashboardExportAccount? Account { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Path = request.RequestUri?.PathAndQuery;
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            Account = account;
            onLoad?.Invoke();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
