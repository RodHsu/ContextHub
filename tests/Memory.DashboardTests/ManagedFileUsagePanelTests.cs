using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class ManagedFileUsagePanelTests
{
    [Fact]
    public async Task A_late_response_for_a_prior_account_cannot_render_usage()
    {
        var authentication = new SwitchableAuthentication();
        var originalAccount = DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User);
        using var handler = new SwitchDuringReadHandler(authentication);
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(ManagedFileUsagePanel.ProjectId)] = "scope-one"
        });

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<ManagedFileUsagePanel>(parameters)).ToHtmlString());

        Assert.Equal(originalAccount, handler.Account);
        Assert.NotEqual(originalAccount, DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User));
        Assert.DoesNotContain("data-usage-metric", html);
    }

    private sealed class SwitchableAuthentication : AuthenticationStateProvider
    {
        private ClaimsPrincipal _principal = CreatePrincipal();

        public void SwitchAccount() => _principal = CreatePrincipal();

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(_principal));

        private static ClaimsPrincipal CreatePrincipal() => new(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D"))
        ], "Synthetic"));
    }

    private sealed class SwitchDuringReadHandler(SwitchableAuthentication authentication) : HttpMessageHandler
    {
        public DashboardExportAccount? Account { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            Account = account;
            authentication.SwitchAccount();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new ManagedFileUsageResult { ReadyObjectCount = 987 })
            });
        }
    }
}
