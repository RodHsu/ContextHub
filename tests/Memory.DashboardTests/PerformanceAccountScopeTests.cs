using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class PerformanceAccountScopeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_old_admin_measurement_cannot_publish_after_the_current_account_loses_the_role(bool notify)
    {
        var authentication = new TestAuthentication();
        var account = DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User);
        using var transport = new PerformanceTransport(account);
        using var http = CreateHttpClient(transport);
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<NavigationManager, FixtureNavigation>()
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Performance>();
        var measuring = renderer.DispatchAsync(Button(), "onclick", new MouseEventArgs());
        try
        {
            await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Button().Disabled);
            await renderer.Dispatcher.InvokeAsync(() => authentication.BecomeMember(notify));
            if (notify) Assert.True(transport.RequestToken.IsCancellationRequested);
        }
        finally
        {
            transport.Release.TrySetResult();
            await measuring.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(Button().Disabled);
        Assert.Single(transport.Requests);
        Assert.DoesNotContain(renderer.Elements(), element => element.Text.Contains("LATE-OLD-ADMIN-MODEL", StringComparison.Ordinal));
        Assert.Contains(renderer.Elements(), element => element.Text.Contains("沒有執行效能量測的權限", StringComparison.Ordinal));

        WorkItemEditorElement Button() => renderer.Elements().Single(element => element.Tag == "button" && element.Text == "開始量測");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_failed_measurement_keeps_the_HTTP_status_and_is_never_reposted(HttpStatusCode status)
    {
        var authentication = new TestAuthentication();
        var account = DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User);
        using var transport = new PerformanceTransport(account, status);
        using var http = CreateHttpClient(transport);
        var client = new ContextHubApiClient(http);
        var request = new PerformanceMeasureRequest("isolated request", MeasurementIterations: 20);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.MeasurePerformanceAsync(request, CancellationToken.None, account));

        Assert.Equal(status, error.StatusCode);
        Assert.Equal(request, Assert.Single(transport.Requests));
    }

    [Fact]
    public async Task An_expired_session_clears_the_draft_and_requires_a_new_binding_even_if_the_old_account_notifies_again()
    {
        var authentication = new TestAuthentication();
        var account = DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User);
        using var transport = new PerformanceTransport(account, HttpStatusCode.Unauthorized);
        using var http = CreateHttpClient(transport);
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<NavigationManager, FixtureNavigation>()
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Performance>();
        var query = renderer.Elements().Single(element => element.Tag == "input" && Equals(element.Attribute("value"), "compose smoke verification"));
        await renderer.DispatchAsync(query, "onchange", new ChangeEventArgs { Value = "protected prior draft" });
        await renderer.DispatchAsync(Button(), "onclick", new MouseEventArgs());

        Assert.Equal("protected prior draft", Assert.Single(transport.Requests).Query);
        Assert.DoesNotContain(renderer.Elements(), element => Equals(element.Attribute("value"), "protected prior draft"));
        Assert.Contains(renderer.Elements(), element => element.Text.Contains("工作階段已失效", StringComparison.Ordinal));
        await renderer.Dispatcher.InvokeAsync(authentication.NotifyCurrent);
        Assert.True(Button().Disabled);
        await renderer.Dispatcher.InvokeAsync(authentication.ReplaceSession);
        Assert.False(Button().Disabled);

        WorkItemEditorElement Button() => renderer.Elements().Single(element => element.Tag == "button" && element.Text == "開始量測");
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler transport)
        => new(new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport })
        {
            BaseAddress = new Uri("https://contexthub.example.test")
        };

    private sealed class FixtureNavigation : NavigationManager
    {
        public FixtureNavigation() => Initialize("https://contexthub.example.test/", "https://contexthub.example.test/performance");
    }

    private sealed class TestAuthentication : AuthenticationStateProvider
    {
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _user = Guid.NewGuid();
        private Guid _session = Guid.NewGuid();
        private TenantUserRole _role = TenantUserRole.Admin;

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new("contexthub:tenant_id", _tenant.ToString("D")), new("contexthub:user_id", _user.ToString("D")),
                    new(DashboardExportAccount.SessionIdClaim, _session.ToString("D")),
                    new(ClaimTypes.Role, _role.ToString())], "Test"))));

        public void BecomeMember(bool notify)
        {
            _role = TenantUserRole.Member;
            if (notify) NotifyCurrent();
        }

        public void NotifyCurrent() => NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());

        public void ReplaceSession()
        {
            _session = Guid.NewGuid();
            NotifyCurrent();
        }
    }

    private sealed class PerformanceTransport(DashboardExportAccount account, HttpStatusCode? failure = null) : HttpMessageHandler
    {
        public List<PerformanceMeasureRequest> Requests { get; } = [];
        public CancellationToken RequestToken { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/performance/measure", request.RequestUri?.AbsolutePath);
            Assert.Equal(account.UserId.ToString("D"), Assert.Single(request.Headers.GetValues("X-ContextHub-Act-As-UserId")));
            Assert.Equal(account.TenantId.ToString("D"), Assert.Single(request.Headers.GetValues("X-ContextHub-Act-As-TenantId")));
            Requests.Add((await request.Content!.ReadFromJsonAsync<PerformanceMeasureRequest>(cancellationToken))!);
            if (failure is { } status) return new HttpResponseMessage(status);

            RequestToken = cancellationToken;
            Started.TrySetResult();
            await Release.Task;
            var metric = new PerformanceMetricResult("ms", 500, 1, 1, 1, 1, 1);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new PerformanceMeasureResult("test", "profile", "LATE-OLD-ADMIN-MODEL", 5, 5,
                    false, 1, 500, 6, 20, 1, 1, 1, PerformanceMeasurementMode.Duration,
                    10, 500, 1000, metric, metric, metric, metric, metric, metric, DateTimeOffset.UnixEpoch))
            };
        }
    }
}
