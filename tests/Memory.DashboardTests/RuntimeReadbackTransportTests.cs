using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class RuntimeReadbackTransportTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task Dashboard_read_preserves_the_HTTP_status_and_uses_the_explicit_account(HttpStatusCode status, bool overview)
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var account = authentication.Account;
        using var handler = new DashboardReadTransport(status, account, overview);
        using var http = new HttpClient(new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = handler })
        {
            BaseAddress = new Uri("https://contexthub.example.test")
        };
        var client = new ContextHubApiClient(http);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => overview
            ? (Task)client.GetOverviewAsync(CancellationToken.None, account)
            : client.GetRuntimeAsync(CancellationToken.None, account));

        Assert.Equal(status, error.StatusCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task A_delayed_refresh_cannot_restore_the_snapshot_or_error_after_the_admin_role_is_removed(HttpStatusCode delayedStatus, bool overview)
    {
        var authentication = new RuntimeAuthentication();
        using var transport = new DeferredDashboardTransport(delayedStatus, overview);
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://contexthub.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<NavigationManager, RuntimeNavigation>()
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        if (overview) await renderer.MountAsync<Home>();
        else await renderer.MountAsync<Runtime>();
        Assert.Contains(renderer.Elements(), node => node.Text.Contains("initial-build", StringComparison.Ordinal));
        var button = Assert.Single(renderer.Elements(), node => node.Tag == "button" && (overview
            ? node.Attributes.TryGetValue("aria-label", out var label) && label?.ToString() == "刷新"
            : node.Text.Trim() == "刷新"));
        var refreshing = renderer.DispatchAsync(button, "onclick", new MouseEventArgs());
        try
        {
            await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (overview)
            {
                var pending = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
                await renderer.Dispatcher.InvokeAsync(() => authentication.Publish(pending.Task));
                try
                {
                    await renderer.FlushAsync();
                    Assert.DoesNotContain(renderer.Elements(), node => node.Text.Contains("initial-build", StringComparison.Ordinal));
                    Assert.Contains(renderer.Elements(), node => node.Text.Contains("載入總覽", StringComparison.Ordinal));
                    await renderer.Dispatcher.InvokeAsync(authentication.RemoveAdminRole);
                }
                finally
                {
                    pending.TrySetResult(await authentication.GetAuthenticationStateAsync());
                }
            }
            else
            {
                await renderer.Dispatcher.InvokeAsync(authentication.RemoveAdminRole);
            }
            AssertNoOldSnapshot();
        }
        finally
        {
            transport.Release.TrySetResult();
            await refreshing.WaitAsync(TimeSpan.FromSeconds(5));
        }
        AssertNoOldSnapshot();

        void AssertNoOldSnapshot()
        {
            Assert.DoesNotContain(renderer.Elements(), node => node.Text.Contains("initial-build", StringComparison.Ordinal) ||
                node.Text.Contains("delayed-build", StringComparison.Ordinal) || node.Text.Contains("503", StringComparison.Ordinal));
            Assert.Contains(renderer.Elements(), node => node.Text.Contains("請確認登入及管理權限", StringComparison.Ordinal));
        }
    }

    private sealed class RuntimeAuthentication : AuthenticationStateProvider
    {
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _user = Guid.NewGuid();
        private TenantUserRole _role = TenantUserRole.Admin;

        private Task<AuthenticationState>? _published;

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => _published ?? Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new("contexthub:tenant_id", _tenant.ToString("D")), new("contexthub:user_id", _user.ToString("D")),
                 new(ClaimTypes.Role, _role.ToString())], "Test"))));

        public void Publish(Task<AuthenticationState> state)
        {
            _published = state;
            NotifyAuthenticationStateChanged(state);
        }

        public void RemoveAdminRole()
        {
            _role = TenantUserRole.Member;
            _published = null;
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }
    }

    private sealed class RuntimeNavigation : NavigationManager
    {
        public RuntimeNavigation() => Initialize("https://contexthub.example.test/", "https://contexthub.example.test/runtime");
    }

    private sealed class DeferredDashboardTransport(HttpStatusCode delayedStatus, bool overview) : HttpMessageHandler
    {
        private int _reads;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _reads) == 1) return Snapshot("initial-build");
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return delayedStatus == HttpStatusCode.OK ? Snapshot("delayed-build") : new HttpResponseMessage(delayedStatus);
        }

        private HttpResponseMessage Snapshot(string version)
            => new(HttpStatusCode.OK)
            {
                Content = overview
                    ? JsonContent.Create(new DashboardOverviewResult("test", version, DateTimeOffset.UnixEpoch,
                        "test", "model", 10, 10, 1, [], [], [], [], [], DateTimeOffset.UnixEpoch))
                    : JsonContent.Create(new DashboardRuntimeResult("test", version, DateTimeOffset.UnixEpoch,
                        "test", "test", "test", "model", 10, 10, 1, 1, false, [], [], DateTimeOffset.UnixEpoch))
            };
    }

    private sealed class DashboardReadTransport(HttpStatusCode status, DashboardExportAccount account, bool overview) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(overview ? "/api/dashboard/overview" : "/api/dashboard/runtime", request.RequestUri?.AbsolutePath);
            Assert.Equal(account.TenantId.ToString("D"), Assert.Single(request.Headers.GetValues("X-ContextHub-Act-As-TenantId")));
            Assert.Equal(account.UserId.ToString("D"), Assert.Single(request.Headers.GetValues("X-ContextHub-Act-As-UserId")));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("Synthetic dashboard diagnostic") });
        }
    }
}
