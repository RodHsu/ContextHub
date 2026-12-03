using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class SkillVersionChangePanelTests
{
    [Fact]
    public async Task A_late_mutation_response_cannot_trigger_readback_under_a_different_account()
    {
        var authentication = new SwitchableAuthentication();
        var original = DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User);
        var version = new SkillVersionSummaryResult(Guid.NewGuid(), Guid.NewGuid(), "1.0.0", SkillLifecycleStatus.Published,
            new string('a', 64), [], [], [], SkillSourceKind.LocalUpload, "fixture:lifecycle", "manual",
            SkillTrustLevel.Unverified, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, null);
        using var handler = new MutationHandler(authentication, version with { Status = SkillLifecycleStatus.Revoked });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(SkillVersionChangePanel.Snapshot)] = new SkillVersionChangePanel.ChangeSnapshot(version.SkillId, "Synthetic skill",
                version, SkillLifecycleStatus.Revoked, 3, version.Id, "1.0.0"),
            [nameof(SkillVersionChangePanel.IsCurrentSelection)] = (Func<bool>)(() => true),
            [nameof(SkillVersionChangePanel.MatchesCurrentSnapshot)] = (Func<bool>)(() => true)
        });
        await renderer.MountAsync<SkillVersionChangePanel>(parameters);
        var reason = renderer.Elements().Single(element => Equals(element.Attribute("name"), "Reason"));
        await renderer.DispatchAsync(reason, reason.Events.ContainsKey("oninput") ? "oninput" : "onchange",
            new ChangeEventArgs { Value = "Synthetic change approval" });
        var form = renderer.Elements().Single(element => element.Tag == "form" && element.Events.ContainsKey("onsubmit"));
        await renderer.DispatchAsync(form, "onsubmit", EventArgs.Empty);

        Assert.Equal(original, handler.Account);
        Assert.NotEqual(original, DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User));
        Assert.Single(handler.Requests);
        Assert.DoesNotContain(renderer.Elements(), element => element.Text.Contains("已確認版本", StringComparison.Ordinal));
    }

    private sealed class SwitchableAuthentication : AuthenticationStateProvider
    {
        private ClaimsPrincipal _current = CreatePrincipal();

        public void SwitchAccount() => _current = CreatePrincipal();

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(_current));

        private static ClaimsPrincipal CreatePrincipal() => new(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D"))
        ], "Synthetic"));
    }

    private sealed class MutationHandler(SwitchableAuthentication authentication, SkillVersionSummaryResult changed) : HttpMessageHandler
    {
        public DashboardExportAccount? Account { get; private set; }
        public List<HttpMethod> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.Method);
            Assert.Equal(HttpMethod.Post, request.Method);
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            Account = account;
            authentication.SwitchAccount();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(changed) });
        }
    }
}
