using System.Net.Http.Json;
using System.Security.Claims;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class PreferencesScopeTests
{
    [Theory]
    [InlineData("GET", "重新整理偏好")]
    [InlineData("POST", "儲存偏好")]
    [InlineData("PATCH", "封存")]
    public async Task Preferences_never_publish_late_results_after_switching_accounts(string method, string label)
    {
        var authentication = new PreferenceAuthentication();
        var originalAccount = await DashboardExportAccount.RequireAsync(authentication);
        var original = Preference("old-account-preference");
        var next = Preference("new-account-preference");
        var delayed = Preference("late-response-preference");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var switchedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DashboardExportAccount? nextAccount = null;
        var holdOriginalRequest = false;
        var newReads = 0;
        using var transport = new PreferenceTransport((request, account) =>
        {
            if (account == originalAccount)
            {
                if (!holdOriginalRequest) return Task.FromResult(Json(new[] { original }));
                request.Method.Method.Should().Be(method);
                started.SetResult();
                return pending.Task;
            }

            account.Should().NotBeNull().And.Be(nextAccount);
            request.Method.Should().Be(HttpMethod.Get);
            ++newReads;
            switchedRead.TrySetResult();
            return Task.FromResult(Json(new[] { next }));
        });
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, authentication);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Preferences>();
        renderer.Elements().Should().Contain(element => element.Text.Contains(original.Title));
        holdOriginalRequest = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var action = ClickAsync(renderer, label);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            authentication.SwitchAccount();
            nextAccount = await DashboardExportAccount.RequireAsync(authentication);
            authentication.Publish();
            await switchedRead.Task.WaitAsync(timeout.Token);
            pending.SetResult(method == "GET" ? Json(new[] { delayed }) : Json(delayed));
            await action.WaitAsync(timeout.Token);
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                var elements = renderer.Elements();
                elements.Should().Contain(element => element.Text.Contains(next.Title));
                elements.Should().NotContain(element => element.Text.Contains(original.Title) || element.Text.Contains(delayed.Title) ||
                    element.Text.Contains("偏好已儲存") || element.Text.Contains("偏好已封存") ||
                    Equals(element.Attribute("value"), original.Key) || Equals(element.Attribute("value"), delayed.Key));
            });
            newReads.Should().Be(1);
        }
        finally
        {
            pending.TrySetCanceled();
            await action;
        }
    }

    [Fact]
    public async Task Preferences_clears_legacy_owner_data_after_read_permission_is_denied()
    {
        var privateItem = Preference("private-legacy-preference");
        var denied = false;
        using var transport = new PreferenceTransport((_, account) =>
        {
            account.Should().BeNull();
            return Task.FromResult(denied
                ? new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                : Json(new[] { privateItem }));
        });
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, new PreferenceAuthentication(legacy: true));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Preferences>();
        renderer.Elements().Should().Contain(element => element.Text.Contains(privateItem.Title));
        denied = true;
        await ClickAsync(renderer, "重新整理偏好");
        renderer.Elements().Should().NotContain(element => element.Text.Contains(privateItem.Title) || Equals(element.Attribute("value"), privateItem.Key));
        renderer.Elements().Should().Contain(element => element.Text.Contains("無法存取偏好清單"));
        renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "儲存偏好").Disabled.Should().BeTrue();
    }

    private static ServiceProvider CreateServices(HttpClient http, AuthenticationStateProvider authentication)
        => new ServiceCollection()
            .AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<NavigationManager, PreferenceNavigation>()
            .BuildServiceProvider();
    private static Task ClickAsync(WorkItemEditorTestRenderer renderer, string label)
        => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == label),
            "onclick", new MouseEventArgs());

    private static UserPreferenceResult Preference(string key)
        => new(Guid.NewGuid(), key, UserPreferenceKind.CommunicationStyle, key, key, "", [], .9m, .9m,
            MemoryStatus.Active, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static HttpResponseMessage Json<T>(T value) => new() { Content = JsonContent.Create(value) };

    private sealed class PreferenceTransport(Func<HttpRequestMessage, DashboardExportAccount?, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            return send(request, account);
        }
    }

    private sealed class PreferenceAuthentication(bool legacy = false) : AuthenticationStateProvider
    {
        private Guid _user = Guid.NewGuid();
        private readonly Guid _tenant = Guid.NewGuid();

        public void SwitchAccount() => _user = Guid.NewGuid();
        public void Publish() => NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(legacy
                ? [new(ClaimTypes.Name, "admin"), new(ClaimTypes.Role, TenantUserRole.Owner.ToString())]
                : [new("contexthub:tenant_id", _tenant.ToString("D")), new("contexthub:user_id", _user.ToString("D"))], "test"))));
    }

    private sealed class PreferenceNavigation : NavigationManager
    {
        public PreferenceNavigation() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/preferences");
    }
}
