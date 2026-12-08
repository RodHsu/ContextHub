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
    public enum DefaultReadback
    {
        PointsToRemoved, Dangling, ClearedWithPublishedSuccessor, PublishedSuccessor,
        ClearedWithoutPublishedSuccessor, InvalidDefaultStatus, DeprecatedDefault,
        OlderMetadata, DefaultChangedWithoutRevision
    }

    [Theory]
    [InlineData(SkillLifecycleStatus.Revoked, DefaultReadback.PointsToRemoved, true)]
    [InlineData(SkillLifecycleStatus.Revoked, DefaultReadback.Dangling, true)]
    [InlineData(SkillLifecycleStatus.Revoked, DefaultReadback.ClearedWithPublishedSuccessor, true)]
    [InlineData(SkillLifecycleStatus.Revoked, DefaultReadback.PublishedSuccessor, true)]
    [InlineData(SkillLifecycleStatus.Revoked, DefaultReadback.ClearedWithoutPublishedSuccessor, true)]
    [InlineData(SkillLifecycleStatus.Archived, DefaultReadback.PointsToRemoved, true)]
    [InlineData(SkillLifecycleStatus.Archived, DefaultReadback.Dangling, true)]
    [InlineData(SkillLifecycleStatus.Archived, DefaultReadback.ClearedWithPublishedSuccessor, true)]
    [InlineData(SkillLifecycleStatus.Archived, DefaultReadback.PublishedSuccessor, true)]
    [InlineData(SkillLifecycleStatus.Archived, DefaultReadback.ClearedWithoutPublishedSuccessor, true)]
    [InlineData(SkillLifecycleStatus.Revoked, DefaultReadback.Dangling, false)]
    [InlineData(SkillLifecycleStatus.Revoked, DefaultReadback.DeprecatedDefault, false)]
    [InlineData(SkillLifecycleStatus.Archived, DefaultReadback.PointsToRemoved, false)]
    [InlineData(SkillLifecycleStatus.Archived, DefaultReadback.InvalidDefaultStatus, false)]
    [InlineData(SkillLifecycleStatus.Archived, DefaultReadback.DeprecatedDefault, false)]
    [InlineData(SkillLifecycleStatus.Archived, DefaultReadback.OlderMetadata, false)]
    [InlineData(SkillLifecycleStatus.Revoked, DefaultReadback.DefaultChangedWithoutRevision, true)]
    public async Task Removing_a_version_requires_a_consistent_default_before_confirming(
        SkillLifecycleStatus target, DefaultReadback shape, bool removingDefault)
    {
        var authentication = new SwitchableAuthentication();
        var account = DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User);
        var published = CreateVersion();
        var archives = target == SkillLifecycleStatus.Archived;
        var version = archives ? published with { Status = SkillLifecycleStatus.Deprecated } : published;
        var removed = archives
            ? version with { Status = target, ArchivedAt = DateTimeOffset.UnixEpoch }
            : version with { Status = target, RevokedAt = DateTimeOffset.UnixEpoch };
        var replacement = published with { Id = Guid.NewGuid(), Version = "2.0.0" };
        if (shape == DefaultReadback.DeprecatedDefault)
            replacement = replacement with { Status = SkillLifecycleStatus.Deprecated };
        var newest = published with { Id = Guid.NewGuid(), Version = "3.0.0" };
        var hasPublished = shape != DefaultReadback.ClearedWithoutPublishedSuccessor;
        SkillVersionSummaryResult[] versions = hasPublished ? [removed, replacement, newest] : [removed];
        // Another authorized change can select an existing Published successor after removing the default.
        var settled = new SkillSummaryResult(version.SkillId, "synthetic", "Synthetic skill", "", "", [], [], "", [],
            default, 5, "", hasPublished ? replacement.Id : null, [], versions, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        var readback = shape switch
        {
            DefaultReadback.PointsToRemoved => settled with { DefaultVersionId = removed.Id },
            DefaultReadback.Dangling => settled with { DefaultVersionId = Guid.NewGuid() },
            DefaultReadback.ClearedWithPublishedSuccessor => settled with { DefaultVersionId = null },
            DefaultReadback.InvalidDefaultStatus => settled with
            {
                Versions = [removed, replacement with { Status = SkillLifecycleStatus.Revoked }, newest]
            },
            DefaultReadback.OlderMetadata => settled with { MetadataVersion = 2 },
            DefaultReadback.DefaultChangedWithoutRevision => settled with { MetadataVersion = 3 },
            _ => settled
        };
        using var handler = new ReadbackHandler(account, removed, readback);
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
        await MountAndSubmitAsync(renderer, version, callback, target, removingDefault ? null : replacement.Id);

        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get }, handler.Requests);
        if (shape is DefaultReadback.PointsToRemoved or DefaultReadback.Dangling or
            DefaultReadback.ClearedWithPublishedSuccessor or DefaultReadback.InvalidDefaultStatus or
            DefaultReadback.OlderMetadata or DefaultReadback.DefaultChangedWithoutRevision)
        {
            Assert.Empty(observed);
            Assert.DoesNotContain(renderer.Elements(), element => element.Text.Contains("已確認版本", StringComparison.Ordinal));
            Assert.DoesNotContain(renderer.Elements(), element => element.Attribute("data-skill-observed-default") is not null);
            Assert.DoesNotContain(renderer.Elements(), element => element.Tag == "button" && element.Text == "重試同一筆變更");
            var retry = renderer.Elements().Single(element => element.Tag == "button" && element.Text == "重新核對狀態");
            handler.Readback = settled;
            await renderer.DispatchAsync(retry, "onclick", EventArgs.Empty);
            Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get, HttpMethod.Get }, handler.Requests);
        }

        Assert.Equal(settled.DefaultVersionId, Assert.Single(observed));
        var confirmation = archives ? "已確認版本 1.0.0 已歸檔。" : "已確認版本 1.0.0 已撤銷。";
        Assert.Contains(renderer.Elements(), element => element.Text.Contains(confirmation, StringComparison.Ordinal));
        var defaultLabel = hasPublished ? replacement.Version : "未設定";
        Assert.Contains(renderer.Elements(), element =>
            element.Attribute("data-skill-observed-default") is not null && element.Text == defaultLabel);
    }

    [Fact]
    public async Task Accepted_version_change_keeps_readback_available_when_the_first_read_is_unchanged()
    {
        var authentication = new SwitchableAuthentication();
        var account = DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User);
        var version = CreateVersion();
        var changed = version with { Status = SkillLifecycleStatus.Deprecated, DeprecatedAt = DateTimeOffset.UnixEpoch };
        var original = new SkillSummaryResult(version.SkillId, "synthetic", "Synthetic skill", "", "", [], [], "", [],
            default, 3, "", version.Id, [], [version], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        using var handler = new ReadbackHandler(account, changed, original);
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var observed = new List<SkillSummaryResult>();
        var callback = EventCallback.Factory.Create<(DashboardExportAccount Account, SkillSummaryResult Skill)>(this, result =>
        {
            Assert.Equal(account, result.Account);
            observed.Add(result.Skill);
        });
        await MountAndSubmitAsync(renderer, version, callback, SkillLifecycleStatus.Deprecated);

        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get }, handler.Requests);
        Assert.Empty(observed);
        Assert.Contains(renderer.Elements(), element => element.Tag == "p" && element.Text.Contains("已收到變更回執", StringComparison.Ordinal));
        Assert.DoesNotContain(renderer.Elements(), element => element.Tag == "button" && element.Text == "重試同一筆變更");
        var recheck = renderer.Elements().Single(element => element.Tag == "button" && element.Text == "重新核對狀態");

        // This lifecycle change updates the version state without changing the Skill's metadata revision or default.
        handler.Readback = original with { Versions = [changed] };
        await renderer.DispatchAsync(recheck, "onclick", EventArgs.Empty);

        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get, HttpMethod.Get }, handler.Requests);
        var confirmed = Assert.Single(observed);
        Assert.Equal(original.MetadataVersion, confirmed.MetadataVersion);
        Assert.Equal(original.DefaultVersionId, confirmed.DefaultVersionId);
        Assert.Equal(SkillLifecycleStatus.Deprecated, Assert.Single(confirmed.Versions).Status);
        Assert.Contains(renderer.Elements(), element => element.Tag == "p" && element.Text.Contains("已標記為過時", StringComparison.Ordinal));
        Assert.DoesNotContain(renderer.Elements(), element => element.Tag == "button" && element.Text == "重新核對狀態");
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
        EventCallback<(DashboardExportAccount Account, SkillSummaryResult Skill)> onObserved = default,
        SkillLifecycleStatus target = SkillLifecycleStatus.Revoked,
        Guid? alternateDefault = null)
    {
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(SkillVersionChangePanel.Snapshot)] = new SkillVersionChangePanel.ChangeSnapshot(version.SkillId, "Synthetic skill",
                version, target, 3, alternateDefault ?? version.Id, alternateDefault.HasValue ? "2.0.0" : "1.0.0"),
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
