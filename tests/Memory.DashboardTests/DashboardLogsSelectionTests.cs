using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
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
                newerRead = ClickAsync("Second log entry");
                await transport.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                outstanding = ClickAsync("查詢");
            }
            else
            {
                outstanding = ClickAsync("First log entry");
            }

            await transport.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            transport.ReleaseSecond.TrySetResult();
            if (!refreshExisting) newerRead = ClickAsync("Second log entry");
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

    private sealed class LogsNavigation : NavigationManager
    {
        public LogsNavigation() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/logs");
    }

    private sealed class NoJavaScript : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
            => ValueTask.FromException<T>(new InvalidOperationException($"Unexpected JavaScript call to {identifier}."));

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<T>(identifier, args);
    }
}
