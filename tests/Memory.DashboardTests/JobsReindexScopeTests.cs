using System.Net.Http.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class JobsReindexScopeTests
{
    [Theory]
    [InlineData("invalid-id", "執行 Reindex", false, null)]
    [InlineData("00000000-0000-0000-0000-000000000000", "排入佇列", false, null)]
    [InlineData("", "執行 Reindex", true, null)]
    [InlineData("   ", "排入佇列", true, null)]
    [InlineData("b1132cfa-1013-4962-9cf9-3d6477e54846", "排入佇列", true, "b1132cfa-1013-4962-9cf9-3d6477e54846")]
    public async Task Jobs_reindex_preserves_explicit_scope(string input, string action, bool enqueued, string? expectedId)
    {
        using var transport = new JobsTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();

        var field = renderer.Elements().Single(item => Equals(item.Attribute("placeholder"), "可留空表示全量"));
        await renderer.DispatchAsync(field, "onchange", new ChangeEventArgs { Value = input });
        var button = renderer.Elements().Single(item => item.Tag == "button" && item.Text.Trim() == action);
        await renderer.DispatchAsync(button, "onclick", new MouseEventArgs());

        if (enqueued)
        {
            var request = transport.ReindexRequests.Should().ContainSingle().Which;
            Guid? expectedMemoryItemId = expectedId is null ? null : Guid.Parse(expectedId);
            request.MemoryItemId.Should().Be(expectedMemoryItemId);
        }
        else
        {
            transport.ReindexRequests.Should().BeEmpty();
            renderer.Elements().Should().Contain(item => item.Text.Contains("請輸入有效的記憶項目 Id", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Jobs_only_publishes_the_latest_read(bool olderFails, bool olderCompletesFirst)
    {
        using var transport = new JobsTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var olderJob = Job(MemoryJobStatus.Pending, MemoryJobType.Reindex);
        var newerJob = Job(MemoryJobStatus.Completed, MemoryJobType.Cleanup);
        var olderResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedOlder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedNewer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ReadJobs = uri =>
        {
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (query["status"] == "Pending" && query["jobType"] == "Reindex")
            {
                startedOlder.SetResult();
                return olderResponse.Task;
            }

            if (query["status"] == "Completed" && query["jobType"] == "Cleanup")
            {
                startedNewer.SetResult();
                return newerResponse.Task;
            }

            throw new InvalidOperationException("Unexpected test filters.");
        };

        await SetFiltersAsync(renderer, olderJob);
        var olderRead = RefreshAsync(renderer);
        Task newerRead = Task.CompletedTask;
        try
        {
            await startedOlder.Task.WaitAsync(timeout.Token);
            await SetFiltersAsync(renderer, newerJob);
            newerRead = RefreshAsync(renderer);
            await startedNewer.Task.WaitAsync(timeout.Token);
            if (olderCompletesFirst)
            {
                CompleteOlder();
                await olderRead.WaitAsync(timeout.Token);
                renderer.Elements().Single(item => item.Tag == "button" && item.Text.Trim() == "執行 Reindex")
                    .Disabled.Should().BeTrue("the current query has not completed");
                AssertNotShown(olderJob);
            }

            newerResponse.SetResult(JobsTransport.Json(new PagedResult<JobListItemResult>([newerJob], 1, 25, 1)));
            await newerRead.WaitAsync(timeout.Token);
            if (!olderCompletesFirst)
            {
                CompleteOlder();
                await olderRead.WaitAsync(timeout.Token);
            }

            AssertNotShown(olderJob);
            var elements = renderer.Elements();
            elements.Should().Contain(item => Equals(item.Attribute("class"), "jobs-id-cell") && item.Text == newerJob.Id.ToString("D"));
            elements.Should().Contain(item => Equals(item.Attribute("class"), "job-detail-id") && item.Text == newerJob.Id.ToString("D"));
            elements.Should().NotContain(item => Equals(item.Attribute("class"), "inline-error"));
            elements.Single(item => item.Tag == "button" && item.Text.Trim() == "執行 Reindex").Disabled.Should().BeFalse();
            transport.ReindexRequests.Should().BeEmpty();
        }
        finally
        {
            olderResponse.TrySetCanceled();
            newerResponse.TrySetCanceled();
            await Task.WhenAll(olderRead, newerRead).WaitAsync(timeout.Token);
        }

        void CompleteOlder() => olderResponse.SetResult(olderFails
            ? new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
            : JobsTransport.Json(new PagedResult<JobListItemResult>([olderJob], 1, 25, 1)));

        void AssertNotShown(JobListItemResult job)
            => renderer.Elements().Should().NotContain(item =>
                (Equals(item.Attribute("class"), "jobs-id-cell") || Equals(item.Attribute("class"), "job-detail-id")) &&
                item.Text == job.Id.ToString("D"));
    }

    [Fact]
    public async Task Jobs_delayed_poll_does_not_replace_the_manual_read()
    {
        using var transport = new JobsTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, pollingSeconds: 1);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var polledJob = Job(MemoryJobStatus.Pending, MemoryJobType.Reindex);
        var manualJob = Job(MemoryJobStatus.Completed, MemoryJobType.Cleanup);
        var startedPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedNextPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polledResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextPollResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var currentReads = 0;
        transport.ReadJobs = uri =>
        {
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (query["status"] == "Pending" && query["jobType"] == "Reindex")
            {
                startedPoll.TrySetResult();
                return polledResponse.Task;
            }

            if (query["status"] == "Completed" && query["jobType"] == "Cleanup")
            {
                if (Interlocked.Increment(ref currentReads) == 1)
                {
                    return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([manualJob], 1, 25, 1)));
                }

                startedNextPoll.TrySetResult();
                return nextPollResponse.Task;
            }

            return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([], 1, 25, 0)));
        };

        try
        {
            await SetFiltersAsync(renderer, polledJob);
            await startedPoll.Task.WaitAsync(timeout.Token);
            await SetFiltersAsync(renderer, manualJob);
            await RefreshAsync(renderer).WaitAsync(timeout.Token);
            polledResponse.SetResult(JobsTransport.Json(new PagedResult<JobListItemResult>([polledJob], 1, 25, 1)));
            await startedNextPoll.Task.WaitAsync(timeout.Token);

            var elements = renderer.Elements();
            elements.Single(item => Equals(item.Attribute("class"), "jobs-id-cell")).Text.Should().Be(manualJob.Id.ToString("D"));
            elements.Single(item => Equals(item.Attribute("class"), "job-detail-id")).Text.Should().Be(manualJob.Id.ToString("D"));
            transport.ReindexRequests.Should().BeEmpty();
        }
        finally
        {
            await renderer.RemoveAsync();
            polledResponse.TrySetCanceled();
            nextPollResponse.TrySetCanceled();
        }
    }

    [Fact]
    public async Task Jobs_reindex_refresh_supersedes_an_inflight_read()
    {
        using var transport = new JobsTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var olderJob = Job(MemoryJobStatus.Completed, MemoryJobType.Reindex);
        var queuedJob = Job(MemoryJobStatus.Pending, MemoryJobType.Reindex);
        var queuedResponse = new TaskCompletionSource<EnqueueReindexResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        transport.ReindexResponse = queuedResponse.Task;
        transport.ReadJobs = _ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                startedRead.SetResult();
                return olderResponse.Task;
            }

            return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([queuedJob], 1, 25, 1)));
        };

        var button = renderer.Elements().Single(item => item.Tag == "button" && item.Text.Trim() == "執行 Reindex");
        var reindex = renderer.DispatchAsync(button, "onclick", new MouseEventArgs());
        Task olderRead = Task.CompletedTask;
        try
        {
            await transport.ReindexStarted.Task.WaitAsync(timeout.Token);
            olderRead = RefreshAsync(renderer);
            await startedRead.Task.WaitAsync(timeout.Token);
            queuedResponse.SetResult(new EnqueueReindexResult(queuedJob.Id, queuedJob.Status));
            await reindex.WaitAsync(timeout.Token);
            olderResponse.SetResult(JobsTransport.Json(new PagedResult<JobListItemResult>([olderJob], 1, 25, 1)));
            await olderRead.WaitAsync(timeout.Token);

            var elements = renderer.Elements();
            elements.Single(item => Equals(item.Attribute("class"), "jobs-id-cell")).Text.Should().Be(queuedJob.Id.ToString("D"));
            elements.Single(item => Equals(item.Attribute("class"), "job-detail-id")).Text.Should().Be(queuedJob.Id.ToString("D"));
            transport.ReindexRequests.Should().ContainSingle();
        }
        finally
        {
            queuedResponse.TrySetCanceled();
            olderResponse.TrySetCanceled();
            await Task.WhenAll(reindex, olderRead).WaitAsync(timeout.Token);
        }
    }

    private static ServiceProvider CreateServices(HttpClient http, int pollingSeconds = 0)
        => new ServiceCollection()
            .AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor>(provider =>
                new JobsRuntimeSettings(provider.GetRequiredService<IInstanceSettingsService>(), pollingSeconds))
            .BuildServiceProvider();

    private static JobListItemResult Job(MemoryJobStatus status, MemoryJobType type)
        => new(Guid.NewGuid(), type, status, "{}", string.Empty, DateTimeOffset.UtcNow, null, null);

    private static async Task SetFiltersAsync(WorkItemEditorTestRenderer renderer, JobListItemResult job)
    {
        await renderer.DispatchAsync(renderer.Elements().First(item => item.Tag == "select"),
            "onchange", new ChangeEventArgs { Value = job.Status.ToString() });
        await renderer.DispatchAsync(renderer.Elements().Last(item => item.Tag == "select"),
            "onchange", new ChangeEventArgs { Value = job.JobType.ToString() });
    }

    private static Task RefreshAsync(WorkItemEditorTestRenderer renderer)
        => renderer.DispatchAsync(renderer.Elements().Single(item => item.Tag == "button" && item.Text.Trim() == "查詢"),
            "onclick", new MouseEventArgs());

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/jobs");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private sealed class JobsRuntimeSettings(IInstanceSettingsService settings, int pollingSeconds) : IDashboardRuntimeSettingsAccessor
    {
        public async Task<InstanceSettingsSnapshot> GetCurrentAsync(CancellationToken cancellationToken)
        {
            var snapshot = await settings.GetSnapshotAsync(cancellationToken);
            return snapshot with { Behavior = snapshot.Behavior with { JobsPollingSeconds = pollingSeconds } };
        }

        public Task RefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class JobsTransport : HttpMessageHandler
    {
        public List<EnqueueReindexRequest> ReindexRequests { get; } = [];
        public TaskCompletionSource ReindexStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<EnqueueReindexResult>? ReindexResponse { get; set; }
        public Func<Uri, Task<HttpResponseMessage>>? ReadJobs { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/jobs/reindex")
            {
                ReindexRequests.Add((await request.Content!.ReadFromJsonAsync<EnqueueReindexRequest>(cancellationToken))!);
                ReindexStarted.TrySetResult();
                var result = ReindexResponse is null
                    ? new EnqueueReindexResult(Guid.NewGuid(), MemoryJobStatus.Pending)
                    : await ReindexResponse.WaitAsync(cancellationToken);
                return Json(result);
            }

            return request.RequestUri!.AbsolutePath switch
            {
                "/api/maintenance/status" => Json(new MaintenanceStatusResult(
                    MaintenancePhase.Inactive, false, string.Empty, string.Empty, null, null, null, null, string.Empty, 15, 0, [])),
                "/api/maintenance/runs" => Json(Array.Empty<MaintenanceRunResult>()),
                "/api/jobs" => ReadJobs is null
                    ? Json(new PagedResult<JobListItemResult>([], 1, 25, 0))
                    : await ReadJobs(request.RequestUri).WaitAsync(cancellationToken),
                _ => throw new InvalidOperationException($"Unexpected test request: {request.RequestUri.AbsolutePath}")
            };
        }

        public static HttpResponseMessage Json<T>(T value) => new() { Content = JsonContent.Create(value) };
    }
}
