using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class DashboardLogsSelectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delayed_log_details_should_not_replace_a_newer_selection(bool refreshExisting)
    {
        using var transport = new LogsTransport(refreshExisting);
        using var http = new HttpClient(transport)
        {
            BaseAddress = new Uri("https://context-hub.example.test")
        };
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime, NoJavaScript>()
            .AddSingleton<AuthenticationStateProvider, LogsAuthentication>()
            .AddSingleton<NavigationManager, LogsNavigation>()
            .AddSingleton(Options.Create(new DashboardOptions { Polling = new() { LogsSeconds = 0 } }))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Logs>();

        if (refreshExisting) await ClickAsync("First log entry");

        var outstanding = Task.CompletedTask;
        var newerRead = Task.CompletedTask;
        try
        {
            if (refreshExisting)
            {
                outstanding = SubmitSearchAsync(renderer);
            }
            else
            {
                outstanding = ClickAsync("First log entry");
            }

            await transport.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            newerRead = ClickAsync("Second log entry");
            if (refreshExisting) await transport.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            transport.ReleaseSecond.TrySetResult();
            await newerRead;
            SelectedMessage().Should().Be("Second log entry");
        }
        finally
        {
            transport.ReleaseSecond.TrySetResult();
            transport.ReleaseFirst.TrySetResult();
            await Task.WhenAll(outstanding, newerRead);
        }

        SelectedMessage().Should().Be("Second log entry");

        Task ClickAsync(string label) => renderer.DispatchAsync(
            renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == label),
            "onclick", new MouseEventArgs());

        string SelectedMessage() => renderer.Elements()
            .First(element => Equals(element.Attribute("class"), "code-block")).Text.Trim();
    }

    private sealed class LogsTransport(bool refreshExisting) : HttpMessageHandler
    {
        private static readonly LogEntryResult First = new(1, "dashboard", "fixture", "Error",
            "First log entry", string.Empty, "first-trace", "first-request", "{}", DateTimeOffset.UnixEpoch);
        private static readonly LogEntryResult Second = First with { Id = 2, Message = "Second log entry" };
        private int _firstReads;

        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath;
            if (path == "/api/logs/1" && (!refreshExisting || Interlocked.Increment(ref _firstReads) > 1))
            {
                FirstStarted.TrySetResult();
                await ReleaseFirst.Task.WaitAsync(cancellationToken);
            }
            else if (path == "/api/logs/2" && refreshExisting)
            {
                SecondStarted.TrySetResult();
                await ReleaseSecond.Task.WaitAsync(cancellationToken);
            }

            return path switch
            {
                "/api/logs/search" => Json(new[] { First, Second }),
                "/api/logs/1" => Json(First),
                "/api/logs/2" => Json(Second),
                _ => throw new InvalidOperationException($"Unexpected fixture request to {path}.")
            };
        }

        private static HttpResponseMessage Json<T>(T value)
            => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("forbidden")]
    [InlineData("role-changed")]
    public async Task Newer_log_read_denial_prevents_older_cached_search_from_repopulating_it(string outcome)
    {
        var authentication = new LogsAuthentication();
        var original = await DashboardExportAccount.RequireAsync(authentication);
        var privateEntry = new LogEntryResult(41, "dashboard", "fixture", "Error",
            "Private cached log", string.Empty, "trace", "request", "{}", DateTimeOffset.UnixEpoch);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searched = false;
        using var transport = new RecordedLogsTransport((request, account) =>
        {
            account.Should().Be(original);
            if (request.RequestUri?.AbsolutePath == "/api/logs/search")
            {
                if (request.RequestUri.Query.Contains("no-match", StringComparison.Ordinal))
                    return Task.FromResult(Json(Array.Empty<LogEntryResult>()));
                if (!searched)
                {
                    searched = true;
                    return Task.FromResult(Json(new[] { privateEntry }));
                }
                started.TrySetResult();
                return pending.Task;
            }
            request.RequestUri?.AbsolutePath.Should().Be("/api/logs/41");
            return Task.FromResult(new HttpResponseMessage(outcome == "missing" ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden));
        });
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime, NoJavaScript>()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<NavigationManager, LogsNavigation>()
            .AddSingleton(Options.Create(new DashboardOptions { Polling = new() { LogsSeconds = 0 } }))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Logs>();

        var list = SubmitSearchAsync(renderer);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (outcome == "role-changed") authentication.RemoveAdminRole();
            else await ClickAsync(privateEntry.Message);
            pending.SetResult(Json(new[] { privateEntry }));
            await list.WaitAsync(TimeSpan.FromSeconds(10));
            renderer.Elements().Should().NotContain(item => item.Text.Contains(privateEntry.Message));
            renderer.Elements().Should().NotContain(item => Equals(item.Attribute("class"), "empty-inline logs-empty-result"));
            renderer.Elements().Should().Contain(item => item.Tag == "button" && item.Text.Trim() == "查詢" && !item.Disabled);
            if (outcome == "missing")
            {
                var keyword = renderer.Elements().Single(item => Equals(item.Attribute("aria-label"), "關鍵字"));
                await renderer.DispatchAsync(keyword, "oninput", new ChangeEventArgs { Value = "no-match" });
                await SubmitSearchAsync(renderer);
                renderer.Elements().Should().Contain(item => Equals(item.Attribute("class"), "empty-inline logs-empty-result"));
                renderer.Elements().Should().NotContain(item => Equals(item.Attribute("class"), "inline-error logs-detail-error"));
            }
        }
        finally
        {
            pending.TrySetCanceled();
            await list;
        }

        Task ClickAsync(string label) => renderer.DispatchAsync(
            renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == label),
            "onclick", new MouseEventArgs());
    }

    [Fact]
    public async Task Delayed_browser_time_resolution_does_not_restore_filters_after_switching_accounts()
    {
        var authentication = new LogsAuthentication();
        var clock = new DelayedClockResolution();
        using var transport = new RecordedLogsTransport((_, _) => Task.FromResult(Json(Array.Empty<LogEntryResult>())));
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime>(clock)
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<NavigationManager, LogsNavigation>()
            .AddSingleton(Options.Create(new DashboardOptions { Polling = new() { LogsSeconds = 0 } }))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Logs>();

        var originalStart = StartInput();
        var originalHandler = originalStart.Events["onchange"];
        var change = renderer.DispatchAsync(originalStart, "onchange", new ChangeEventArgs { Value = "2026-11-01T01:40:00" });
        try
        {
            await clock.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await renderer.Dispatcher.InvokeAsync(authentication.SwitchAdmin);
            await renderer.FlushAsync();
            Assert.NotEqual(originalHandler, StartInput().Events["onchange"]);
            Assert.Empty(StartInput().Attribute("value")?.ToString() ?? string.Empty);
        }
        finally
        {
            var earlier = new DateTimeOffset(2026, 11, 1, 5, 40, 0, TimeSpan.Zero);
            clock.Release.TrySetResult([earlier, earlier.AddHours(1)]);
            await change.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Empty(StartInput().Attribute("value")?.ToString() ?? string.Empty);
        Assert.DoesNotContain(renderer.Elements(), element => element.Text.Contains("開始時間出現次序", StringComparison.Ordinal));

        WorkItemEditorElement StartInput() => renderer.Elements().First(element =>
            element.Tag == "input" && Equals(element.Attribute("placeholder"), "yyyy/mm/dd HH:mm:ss"));
    }

    private sealed class DelayedClockResolution : IJSRuntime
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<DateTimeOffset[]> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, CancellationToken.None, args);

        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Assert.Equal("contextHubTime.parseLocalTimestamp", identifier);
            Started.TrySetResult();
            return (T)(object)await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class RecordedLogsTransport(Func<HttpRequestMessage, DashboardExportAccount?, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            return send(request, account);
        }
    }

    private static HttpResponseMessage Json<T>(T value)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private static Task SubmitSearchAsync(WorkItemEditorTestRenderer renderer) => renderer.DispatchAsync(
        renderer.Elements().Single(element => element.Tag == "form" && Equals(element.Attribute("id"), "logs-query")),
        "onsubmit", EventArgs.Empty);

    private sealed class LogsNavigation : NavigationManager
    {
        public LogsNavigation() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/logs");
    }

    private sealed class LogsAuthentication : AuthenticationStateProvider
    {
        private ClaimsPrincipal _user = new(new ClaimsIdentity(
            [new(ClaimTypes.Role, "Admin"), new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
             new("contexthub:user_id", Guid.NewGuid().ToString("D"))], "test"));

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(_user));

        public void RemoveAdminRole()
            => _user = new ClaimsPrincipal(new ClaimsIdentity(_user.Claims.Where(claim => claim.Type != ClaimTypes.Role), "test"));

        public void SwitchAdmin()
        {
            _user = new ClaimsPrincipal(new ClaimsIdentity(_user.Claims.Where(claim => claim.Type != "contexthub:user_id")
                .Append(new Claim("contexthub:user_id", Guid.NewGuid().ToString("D"))), "test"));
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }
    }

    private sealed class NoJavaScript : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
            => ValueTask.FromException<T>(new InvalidOperationException($"Unexpected JavaScript call to {identifier}."));

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<T>(identifier, args);
    }
}
