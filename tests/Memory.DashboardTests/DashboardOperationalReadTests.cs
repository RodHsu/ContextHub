using System.Reflection;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.DashboardTests;

public sealed class DashboardOperationalReadTests
{
    [Fact]
    public async Task Changing_sources_discards_the_previous_source_sync_history()
    {
        var now = DateTimeOffset.UtcNow;
        var first = Source("First source");
        var second = Source("Second source");
        var third = Source("Third source");
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<IReadOnlyList<SourceSyncRunResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = Services((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetSourcesAsync) => Task.FromResult<IReadOnlyList<SourceConnectionResult>>([first, second, third]),
            nameof(IContextHubApiClient.GetSourceRunsAsync) when Equals(args[0], first.Id) =>
                Task.FromResult<IReadOnlyList<SourceSyncRunResult>>([Run(first, "initial-cursor")]),
            nameof(IContextHubApiClient.GetSourceRunsAsync) when Equals(args[0], second.Id) => DelaySecond(),
            nameof(IContextHubApiClient.GetSourceRunsAsync) when Equals(args[0], third.Id) =>
                Task.FromResult<IReadOnlyList<SourceSyncRunResult>>([Run(third, "current-cursor")]),
            _ => throw new InvalidOperationException(method)
        });
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Sources>();
        var previous = SelectAsync(second.Name);
        try
        {
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Text(renderer).Should().NotContain("initial-cursor");
            await SelectAsync(third.Name);
            Text(renderer).Should().Contain("current-cursor");
            delayed.SetResult([Run(second, "stale-cursor")]);
            await previous;
            Text(renderer).Should().Contain("current-cursor").And.NotContain("stale-cursor");
        }
        finally
        {
            delayed.TrySetCanceled();
            await previous;
        }

        SourceConnectionResult Source(string title)
            => new(Guid.NewGuid(), "ContextHub", title, SourceKind.LocalRepo, true, "{}", false, string.Empty, null, now, now);
        SourceSyncRunResult Run(SourceConnectionResult source, string cursor)
            => new(Guid.NewGuid(), source.Id, source.ProjectId, SourceSyncTrigger.Manual, SourceSyncStatus.Completed,
                1, 1, 0, 0, string.Empty, cursor, string.Empty, now, now);
        Task<IReadOnlyList<SourceSyncRunResult>> DelaySecond()
        {
            requested.TrySetResult();
            return delayed.Task;
        }

        Task SelectAsync(string name) => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "article" &&
            element.Text.Contains(name, StringComparison.Ordinal) && element.Events.ContainsKey("onclick")), "onclick", new MouseEventArgs());
    }

    [Fact]
    public async Task Connectivity_load_failure_can_be_retried_without_recreating_the_page()
    {
        var fail = true;
        using var services = Services((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetAgentConnectivitySettingsAsync) => Task.FromResult(
                new AgentConnectivitySettingsResult(true, AgentConnectivityTelemetryProfile.Balanced, 1, 1, 1, 1, 1, 1, 1, 1)),
            nameof(IContextHubApiClient.GetAgentConnectivityStatusAsync) => Task.FromResult(
                new AgentConnectivityStatusResult("ContextHub", AgentConnectivityStatus.Healthy, null, 1, 0, 0, 1, "synthetic-status")),
            nameof(IContextHubApiClient.GetAgentConnectivitySummariesAsync) => fail
                ? Task.FromException<IReadOnlyList<AgentConnectivitySummaryResult>>(new HttpRequestException("Synthetic failure"))
                : Task.FromResult<IReadOnlyList<AgentConnectivitySummaryResult>>([]),
            nameof(IContextHubApiClient.GetRecentAgentConnectivityObservationsAsync) =>
                Task.FromResult<IReadOnlyList<AgentConnectivityRecentObservationResult>>([]),
            _ => throw new InvalidOperationException(method)
        });
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Connectivity>();
        Text(renderer).Should().Contain("無法載入 Agent 連線資料").And.NotContain("synthetic-status");
        fail = false;
        await renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" &&
            element.Text.Trim() == "重新整理"), "onclick", new MouseEventArgs());
        Text(renderer).Should().Contain("synthetic-status").And.NotContain("無法載入 Agent 連線資料");
    }

    private static string Text(WorkItemEditorTestRenderer renderer)
        => string.Join(' ', renderer.Elements().Select(element => element.Text));

    private static ServiceProvider Services(Func<string, object?[], object?> respond)
    {
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (name, args) => respond(name, args);
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(api)
            .AddSingleton<NavigationManager, TestNavigation>()
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://contexthub.example.test/", "https://contexthub.example.test/");
    }
}
