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
            => new(Guid.NewGuid(), ProjectContext.DefaultProjectId, title, SourceKind.LocalRepo, true, "{}", false, string.Empty, null, now, now);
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
            element.Text.Trim() == "重試查詢"), "onclick", new MouseEventArgs());
        Text(renderer).Should().Contain("synthetic-status").And.NotContain("無法載入 Agent 連線資料");
    }

    [Fact]
    public async Task Changing_source_project_ignores_the_previous_save_readback_even_if_it_completes_late()
    {
        var instant = DateTimeOffset.UnixEpoch;
        var first = new SourceConnectionResult(Guid.NewGuid(), ProjectContext.DefaultProjectId, "ORIGINAL-SOURCE-A",
            SourceKind.LocalDocs, false, "{}", false, string.Empty, null, instant, instant);
        var acknowledged = first with { Name = "LATE-SOURCE-A", UpdatedAt = instant.AddMinutes(1) };
        var next = first with { Id = Guid.NewGuid(), ProjectId = "different-project", Name = "CURRENT-SOURCE-B" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<IReadOnlyList<SourceConnectionResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        var initialRead = true;
        var calls = new List<string>();
        using var services = Services((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetSourcesAsync) => Catalog((SourceListRequest)args[0]!),
            nameof(IContextHubApiClient.GetSourceRunsAsync) => Task.FromResult<IReadOnlyList<SourceSyncRunResult>>([]),
            nameof(IContextHubApiClient.UpdateSourceAsync) => Save((SourceConnectionUpdateRequest)args[0]!),
            _ => throw new InvalidOperationException(method)
        });

        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Sources>();
        await ClickAsync("編輯");
        var name = renderer.Elements().Single(element => element.Tag == "input" &&
            (element.Attribute("placeholder") as string)?.StartsWith("例如：", StringComparison.Ordinal) == true);
        await renderer.DispatchAsync(name, "onchange", new ChangeEventArgs { Value = acknowledged.Name });

        var save = ClickAsync("儲存來源");
        var timeout = TimeSpan.FromSeconds(8);
        try
        {
            await started.Task.WaitAsync(timeout);
            var project = renderer.Elements().Single(element => element.Tag == "input" && Equals(element.Attribute("placeholder"), "ContextHub"));
            await renderer.DispatchAsync(project, "onchange", new ChangeEventArgs { Value = next.ProjectId });
            delayed.SetResult([acknowledged]);
            await save.WaitAsync(timeout);

            Text(renderer).Should().NotContain(acknowledged.Name).And.NotContain("已從清單讀回確認");
            await ClickAsync("重新整理");
            Text(renderer).Should().Contain(next.Name).And.NotContain(acknowledged.Name);
            Assert.Equal([first.ProjectId, first.ProjectId, next.ProjectId], calls);
            Assert.Equal(1, writes);
        }
        finally
        {
            delayed.TrySetCanceled();
            await save;
        }

        Task ClickAsync(string label)
            => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == label),
                "onclick", new MouseEventArgs());

        Task<IReadOnlyList<SourceConnectionResult>> Catalog(SourceListRequest request)
        {
            calls.Add(request.ProjectId);
            if (request.ProjectId == next.ProjectId)
                return Task.FromResult<IReadOnlyList<SourceConnectionResult>>([next]);
            Assert.Equal(first.ProjectId, request.ProjectId);
            if (initialRead)
            {
                initialRead = false;
                return Task.FromResult<IReadOnlyList<SourceConnectionResult>>([first]);
            }
            started.TrySetResult();
            return delayed.Task;
        }

        Task<SourceConnectionResult> Save(SourceConnectionUpdateRequest request)
        {
            Assert.Equal(first.Id, request.Id);
            Assert.Equal(first.ProjectId, request.ProjectId);
            Assert.Equal(acknowledged.Name, request.Name);
            Assert.Null(request.SecretJson);
            Assert.Equal(1, ++writes);
            return Task.FromResult(acknowledged);
        }
    }

    [Theory]
    [InlineData("", "existing-project", "match")]
    [InlineData("destination-project", "destination-project", "match")]
    [InlineData("", "existing-project", "wrong-source")]
    [InlineData("", "existing-project", "wrong-project")]
    public async Task Source_save_readback_honors_the_original_edit_scope_and_rejects_unmatched_receipts(
        string enteredProject, string expectedProject, string outcome)
    {
        var instant = DateTimeOffset.UnixEpoch;
        var original = new SourceConnectionResult(Guid.NewGuid(), "existing-project", "SYNTHETIC-ORIGINAL",
            SourceKind.LocalDocs, false, "{}", false, string.Empty, null, instant, instant);
        var acknowledged = original with
        {
            ProjectId = expectedProject,
            Name = "SYNTHETIC-UPDATED",
            UpdatedAt = instant.AddMinutes(1)
        };
        var filler = original with { Id = Guid.NewGuid(), ProjectId = expectedProject, Name = "SYNTHETIC-OTHER" };
        var expectedCalls = new List<string> { ProjectContext.DefaultProjectId, original.ProjectId };
        var actualCalls = new List<string>();
        var writes = 0;
        using var services = Services((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetSourcesAsync) => Catalog((SourceListRequest)args[0]!),
            nameof(IContextHubApiClient.GetSourceRunsAsync) => Task.FromResult<IReadOnlyList<SourceSyncRunResult>>([]),
            nameof(IContextHubApiClient.UpdateSourceAsync) => Save((SourceConnectionUpdateRequest)args[0]!),
            _ => throw new InvalidOperationException(method)
        });

        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Sources>();
        await EnterProjectAsync(original.ProjectId);
        await ClickAsync("重新整理");
        await ClickAsync("編輯");
        var name = renderer.Elements().Single(element => element.Tag == "input" &&
            (element.Attribute("placeholder") as string)?.StartsWith("例如：", StringComparison.Ordinal) == true);
        await renderer.DispatchAsync(name, "onchange", new ChangeEventArgs { Value = acknowledged.Name });
        await EnterProjectAsync(enteredProject);
        if (expectedProject == "destination-project")
        {
            Text(renderer).Should().NotContain(original.Name);
            Assert.False(Button("儲存來源").Disabled);
            renderer.Elements().Should().NotContain(element => element.Tag == "button" && element.Text.Trim() == "立即同步");
        }

        await ClickAsync("儲存來源");

        if (outcome == "match")
        {
            expectedCalls.Add(expectedProject);
            Text(renderer).Should().Contain("已從清單讀回確認");
            renderer.Elements().Should().Contain(element => element.Tag == "dd" && element.Text == acknowledged.Name);
        }
        else
        {
            Assert.Equal(expectedCalls, actualCalls);
            Text(renderer).Should().Contain("儲存回覆與原操作不符").And.NotContain("已從清單讀回確認");
            Assert.True(Button("儲存來源").Disabled);
            await ClickAsync("重新整理");
            expectedCalls.Add(expectedProject);
            Text(renderer).Should().Contain("無法核對原儲存回覆").And.NotContain("已從清單讀回確認");
        }

        Assert.Equal(expectedCalls, actualCalls);
        Assert.Equal(1, writes);

        Task ClickAsync(string label) => renderer.DispatchAsync(Button(label), "onclick", new MouseEventArgs());

        Task EnterProjectAsync(string value)
            => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "input" && Equals(element.Attribute("placeholder"), "ContextHub")),
                "onchange", new ChangeEventArgs { Value = value });

        WorkItemEditorElement Button(string label)
            => renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == label);

        Task<IReadOnlyList<SourceConnectionResult>> Catalog(SourceListRequest request)
        {
            actualCalls.Add(request.ProjectId);
            return Task.FromResult<IReadOnlyList<SourceConnectionResult>>(writes == 1 && request.ProjectId == expectedProject
                ? [filler, acknowledged]
                : request.ProjectId == original.ProjectId ? [original] : []);
        }

        Task<SourceConnectionResult> Save(SourceConnectionUpdateRequest request)
        {
            Assert.Equal(original.Id, request.Id);
            Assert.Equal(enteredProject, request.ProjectId);
            Assert.Equal(acknowledged.Name, request.Name);
            Assert.Null(request.SecretJson);
            Assert.Equal(1, ++writes);
            return Task.FromResult(outcome switch
            {
                "wrong-source" => acknowledged with { Id = filler.Id },
                "wrong-project" => acknowledged with { ProjectId = "unrequested-project" },
                _ => acknowledged
            });
        }
    }

    [Fact]
    public async Task Changing_the_idle_source_project_clears_old_rows_and_ignores_their_late_history()
    {
        var instant = DateTimeOffset.UnixEpoch;
        var old = new SourceConnectionResult(Guid.NewGuid(), ProjectContext.DefaultProjectId, "PREVIOUS-ONLY-SOURCE",
            SourceKind.LocalDocs, false, "{}", false, string.Empty, null, instant, instant);
        var selected = old with { Id = Guid.NewGuid(), Name = "PREVIOUS-SELECTED-SOURCE" };
        var current = old with { Id = Guid.NewGuid(), ProjectId = "current-project", Name = "CURRENT-AUTHORIZED-SOURCE" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<IReadOnlyList<SourceSyncRunResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readProjects = new List<string>();
        using var services = Services((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetSourcesAsync) => Catalog((SourceListRequest)args[0]!),
            nameof(IContextHubApiClient.GetSourceRunsAsync) when Equals(args[0], selected.Id) && Equals(args[1], old.ProjectId) => Delay(),
            nameof(IContextHubApiClient.GetSourceRunsAsync) when Equals(args[0], old.Id) && Equals(args[1], old.ProjectId)
                || Equals(args[0], current.Id) && Equals(args[1], current.ProjectId) => Task.FromResult<IReadOnlyList<SourceSyncRunResult>>([]),
            _ => throw new InvalidOperationException(method)
        });

        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Sources>();
        var oldButton = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == selected.Name);
        var readInFlight = renderer.DispatchAsync(oldButton, "onclick", new MouseEventArgs());
        var timeout = TimeSpan.FromSeconds(8);
        try
        {
            await started.Task.WaitAsync(timeout);
            var project = renderer.Elements().Single(element => element.Tag == "input" && Equals(element.Attribute("placeholder"), "ContextHub"));
            await renderer.DispatchAsync(project, "onchange", new ChangeEventArgs { Value = current.ProjectId });
            Text(renderer).Should().NotContain(old.Name).And.NotContain(selected.Name);
            Assert.DoesNotContain(renderer.Elements(), element => element.Tag == "button" && element.Text.Trim() == "立即同步");
            Assert.True(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "儲存來源").Disabled);
            delayed.SetResult([new(Guid.NewGuid(), selected.Id, old.ProjectId, SourceSyncTrigger.Manual, SourceSyncStatus.Completed,
                1, 1, 0, 0, string.Empty, "PREVIOUS-SCOPE-HISTORY", string.Empty, instant, instant)]);
            await readInFlight.WaitAsync(timeout);
            Text(renderer).Should().NotContain("PREVIOUS-SCOPE-HISTORY");
            var refresh = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "重新整理");
            await renderer.DispatchAsync(refresh, "onclick", new MouseEventArgs());
            Text(renderer).Should().Contain(current.Name).And.NotContain(old.Name).And.NotContain(selected.Name);
            Assert.Equal([old.ProjectId, current.ProjectId], readProjects);
        }
        finally
        {
            delayed.TrySetCanceled();
            await readInFlight;
        }

        Task<IReadOnlyList<SourceConnectionResult>> Catalog(SourceListRequest request)
        {
            readProjects.Add(request.ProjectId);
            // An unexpected old-scope row must not survive a fresh response for the new project.
            return Task.FromResult<IReadOnlyList<SourceConnectionResult>>(request.ProjectId == current.ProjectId ? [current, old] : [old, selected]);
        }

        Task<IReadOnlyList<SourceSyncRunResult>> Delay()
        {
            started.TrySetResult();
            return delayed.Task;
        }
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
