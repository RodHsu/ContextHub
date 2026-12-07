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
    public enum DefaultReadback { Dangling, ClearedWithPublishedSuccessor, PublishedSuccessor, ClearedWithoutPublishedSuccessor }

    [Theory]
    [InlineData(DefaultReadback.Dangling)]
    [InlineData(DefaultReadback.ClearedWithPublishedSuccessor)]
    [InlineData(DefaultReadback.PublishedSuccessor)]
    [InlineData(DefaultReadback.ClearedWithoutPublishedSuccessor)]
    public async Task Revoking_the_default_requires_a_settled_default_before_confirming(DefaultReadback shape)
    {
        var authentication = new SwitchableAuthentication();
        var account = DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User);
        var version = CreateVersion();
        var revoked = version with { Status = SkillLifecycleStatus.Revoked, RevokedAt = DateTimeOffset.UnixEpoch };
        var replacement = version with { Id = Guid.NewGuid(), Version = "2.0.0" };
        var newest = version with { Id = Guid.NewGuid(), Version = "3.0.0" };
        var hasPublished = shape != DefaultReadback.ClearedWithoutPublishedSuccessor;
        SkillVersionSummaryResult[] versions = hasPublished ? [revoked, replacement, newest] : [revoked];
        // Another authorized change can select an existing Published successor after the revocation.
        var settled = new SkillSummaryResult(version.SkillId, "synthetic", "Synthetic skill", "", "", [], [], "", [],
            default, 5, "", hasPublished ? replacement.Id : null, [], versions, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        var readback = shape switch
        {
            DefaultReadback.Dangling => settled with { DefaultVersionId = Guid.NewGuid() },
            DefaultReadback.ClearedWithPublishedSuccessor => settled with { DefaultVersionId = null },
            _ => settled
        };
        using var handler = new ReadbackHandler(account, revoked, readback);
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var observed = new List<Guid?>();
        var callback = EventCallback.Factory.Create<(DashboardExportAccount Account, SkillSummaryResult Skill)>(this, result =>
        {
            Assert.Equal(account, result.Account);
            observed.Add(result.Skill.DefaultVersionId);
        });
        await MountAndSubmitAsync(renderer, version, callback);

        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get }, handler.Requests);
        if (shape is DefaultReadback.Dangling or DefaultReadback.ClearedWithPublishedSuccessor)
        {
            Assert.Empty(observed);
            Assert.DoesNotContain(renderer.Elements(), element => element.Text.Contains("已確認版本", StringComparison.Ordinal));
            Assert.DoesNotContain(renderer.Elements(), element => element.Attribute("data-skill-observed-default") is not null);
            var retry = renderer.Elements().Single(element => element.Tag == "button" && element.Text == "重新核對狀態");
            handler.Readback = settled;
            await renderer.DispatchAsync(retry, "onclick", EventArgs.Empty);
            Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get, HttpMethod.Get }, handler.Requests);
        }

        Assert.Equal(settled.DefaultVersionId, Assert.Single(observed));
        Assert.Contains(renderer.Elements(), element => element.Text.Contains("已確認版本 1.0.0 已撤銷。", StringComparison.Ordinal));
        var defaultLabel = hasPublished ? replacement.Version : "未設定";
        Assert.Contains(renderer.Elements(), element =>
            element.Attribute("data-skill-observed-default") is not null && element.Text == defaultLabel);
    }

    [Fact]
    public async Task A_late_mutation_response_cannot_trigger_readback_under_a_different_account()
    {
        var authentication = new SwitchableAuthentication();
        var original = DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User);
        var version = CreateVersion();
        using var handler = new MutationHandler(authentication, version with { Status = SkillLifecycleStatus.Revoked });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await MountAndSubmitAsync(renderer, version);

        Assert.Equal(original, handler.Account);
        Assert.NotEqual(original, DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User));
        Assert.Single(handler.Requests);
        Assert.DoesNotContain(renderer.Elements(), element => element.Text.Contains("已確認版本", StringComparison.Ordinal));
    }

    private static SkillVersionSummaryResult CreateVersion()
        => new(Guid.NewGuid(), Guid.NewGuid(), "1.0.0", SkillLifecycleStatus.Published,
            new string('a', 64), [], [], [], SkillSourceKind.LocalUpload, "fixture:lifecycle", "manual",
            SkillTrustLevel.Unverified, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, null);

    private static async Task MountAndSubmitAsync(WorkItemEditorTestRenderer renderer, SkillVersionSummaryResult version,
        EventCallback<(DashboardExportAccount Account, SkillSummaryResult Skill)> onObserved = default)
    {
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(SkillVersionChangePanel.Snapshot)] = new SkillVersionChangePanel.ChangeSnapshot(version.SkillId, "Synthetic skill",
                version, SkillLifecycleStatus.Revoked, 3, version.Id, "1.0.0"),
            [nameof(SkillVersionChangePanel.IsCurrentSelection)] = (Func<bool>)(() => true),
            [nameof(SkillVersionChangePanel.MatchesCurrentSnapshot)] = (Func<bool>)(() => true),
            [nameof(SkillVersionChangePanel.OnObserved)] = onObserved
        });
        await renderer.MountAsync<SkillVersionChangePanel>(parameters);
        var reason = renderer.Elements().Single(element => Equals(element.Attribute("name"), "Reason"));
        await renderer.DispatchAsync(reason, reason.Events.ContainsKey("oninput") ? "oninput" : "onchange",
            new ChangeEventArgs { Value = "Synthetic change approval" });
        var form = renderer.Elements().Single(element => element.Tag == "form" && element.Events.ContainsKey("onsubmit"));
        await renderer.DispatchAsync(form, "onsubmit", EventArgs.Empty);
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

    private sealed class ReadbackHandler(DashboardExportAccount account, SkillVersionSummaryResult changed, SkillSummaryResult initialReadback)
        : HttpMessageHandler
    {
        public SkillSummaryResult Readback { get; set; } = initialReadback;
        public List<HttpMethod> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.Method);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var requestAccount));
            Assert.Equal(account, requestAccount);
            var content = request.Method == HttpMethod.Post ? JsonContent.Create(changed) : JsonContent.Create(Readback);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
