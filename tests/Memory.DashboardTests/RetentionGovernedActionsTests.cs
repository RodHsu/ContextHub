using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class RetentionGovernedActionsTests
{
    private static readonly Guid CandidateId = Guid.Parse("62000000-0000-0000-0000-000000000001");
    private const string Project = "retention-review-fixture";

    [Fact]
    public async Task Eligible_preview_only_exports_the_edited_local_review_plan()
    {
        using var transport = new RetentionTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        var clipboard = new ReviewPlanClipboard();
        using var services = CreateServices(http, clipboard);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Retention>();

        await ClickAsync(renderer, "預覽刪除");
        renderer.Elements().Should().Contain(element => element.Text.Contains("Synthetic deletion candidate", StringComparison.Ordinal));
        renderer.Elements().Should().NotContain(element => element.Tag == "button" &&
            element.Text.Contains("套用自動刪除", StringComparison.Ordinal));
        transport.Requests.Should().ContainSingle().Which.Mode.Should().Be(MemoryDataRetentionRunMode.PreviewDelete);

        var action = renderer.Elements().Last(element => element.Tag == "select");
        await renderer.DispatchAsync(action, "onchange", new ChangeEventArgs { Value = "Keep" });
        var note = renderer.Elements().Single(element => element.Tag == "textarea");
        await renderer.DispatchAsync(note, "onchange", new ChangeEventArgs { Value = "保留供後續審核" });
        await ClickAsync(renderer, "複製整理計畫");

        using var plan = JsonDocument.Parse(clipboard.Copies.Should().ContainSingle().Which);
        var item = plan.RootElement.EnumerateArray().Should().ContainSingle().Which;
        item.GetProperty("memoryId").GetGuid().Should().Be(CandidateId);
        item.GetProperty("projectId").GetString().Should().Be(Project);
        item.GetProperty("recommendedAction").GetString().Should().Be("Delete");
        item.GetProperty("selectedAction").GetString().Should().Be("Keep");
        item.GetProperty("note").GetString().Should().Be("保留供後續審核");
        transport.Requests.Should().ContainSingle();

        await ClickAsync(renderer, "重新分類");
        transport.Requests.Select(request => request.Mode).Should().Equal(
            MemoryDataRetentionRunMode.PreviewDelete, MemoryDataRetentionRunMode.Classify);
        renderer.Elements().Should().Contain(element => element.Attribute("class") as string == "status-badge neutral" &&
            element.Text.Trim() == "分類");
    }

    [Fact]
    public async Task A_newer_readable_run_updates_the_recommendation_without_losing_the_review_draft()
    {
        using var transport = new RetentionTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        var clipboard = new ReviewPlanClipboard();
        using var services = CreateServices(http, clipboard);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Retention>();

        await ClickAsync(renderer, "預覽刪除");
        var action = renderer.Elements().Last(element => element.Tag == "select");
        await renderer.DispatchAsync(action, "onchange", new ChangeEventArgs { Value = "Keep" });
        var note = renderer.Elements().Single(element => element.Tag == "textarea");
        await renderer.DispatchAsync(note, "onchange", new ChangeEventArgs { Value = "Existing review note" });

        var started = DateTimeOffset.UtcNow.AddMinutes(1);
        transport.Runs =
        [
            new(Guid.NewGuid(), MaintenanceRunType.MemoryDataRetention, MaintenanceRunStatus.Failed,
                started.AddMinutes(2), started.AddMinutes(3), "schedule", "{}", """
                {
                  "reviewCandidateCount": 1,
                  "reviewCandidates": [{"memoryId":"62000000-0000-0000-0000-000000000001",
                    "projectId":"retention-review-fixture","title":"Incomplete candidate from a failed run",
                    "recommendedAction":"Delete"}]
                }
                """, "Synthetic failure"),
            new(Guid.NewGuid(), MaintenanceRunType.MemoryDataRetention, MaintenanceRunStatus.Running,
                started.AddMinutes(1), null, "schedule", "{}", "{}", ""),
            new(Guid.NewGuid(), MaintenanceRunType.MemoryDataRetention, MaintenanceRunStatus.Completed,
                started, started.AddSeconds(1), "schedule", "{}", """
                {
                  "autoDeleteCandidateCount": 0,
                  "reviewCandidateCount": 1,
                  "reviewCandidates": [{"memoryId":"62000000-0000-0000-0000-000000000001",
                    "projectId":"retention-review-fixture","title":"Updated review candidate",
                    "recommendedAction":"Archive","reasonCodes":["latestReviewSignal"]}]
                }
                """, "")
        ];
        await ClickAsync(renderer, "重新分類");
        await ClickAsync(renderer, "複製整理計畫");

        using var plan = JsonDocument.Parse(clipboard.Copies.Should().ContainSingle().Which);
        var item = plan.RootElement.EnumerateArray().Should().ContainSingle().Which;
        item.GetProperty("kind").GetString().Should().Be("review");
        item.GetProperty("title").GetString().Should().Be("Updated review candidate");
        item.GetProperty("recommendedAction").GetString().Should().Be("Archive");
        item.GetProperty("selectedAction").GetString().Should().Be("Keep");
        item.GetProperty("note").GetString().Should().Be("Existing review note");
        item.GetProperty("reasonCodes")[0].GetString().Should().Be("latestReviewSignal");
    }

    [Fact]
    public async Task Jobs_retention_quick_action_still_classifies_without_direct_delete()
    {
        using var transport = new RetentionTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, new ReviewPlanClipboard());
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();

        await ClickAsync(renderer, "快速產生清單");

        transport.Requests.Should().ContainSingle().Which.Mode.Should().Be(MemoryDataRetentionRunMode.Classify);
        renderer.Elements().Should().NotContain(element => element.Tag == "button" &&
            element.Text.Contains("套用自動刪除", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_failure_clears_the_previous_accounts_candidate_and_draft(bool readHistory)
    {
        using var transport = new RetentionTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        var authentication = new TestAuthentication();
        using var services = CreateServices(http, new ReviewPlanClipboard(), authentication);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Retention>();
        await ClickAsync(renderer, "預覽刪除");
        var note = renderer.Elements().Single(element => element.Tag == "textarea");
        await renderer.DispatchAsync(note, "onchange", new ChangeEventArgs { Value = "Old account review draft" });

        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var method = readHistory ? HttpMethod.Get : HttpMethod.Post;
        transport.OverrideResponse = request => request.Method == method ? FailAsync() : null;

        var action = ClickAsync(renderer, readHistory ? "重新讀取歷史" : "預覽刪除");
        try
        {
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            authentication.Username = "next-retention-account";
            release.SetResult();
            await action;

            renderer.Elements().Should().NotContain(element =>
                element.Tag == "textarea" || element.Text.Contains("Synthetic deletion candidate", StringComparison.Ordinal));
            renderer.Elements().Should().NotContain(element =>
                Equals(element.Attribute("role"), "alert") && element.Text.Contains("503", StringComparison.Ordinal));
        }
        finally
        {
            release.TrySetResult();
            await action;
        }

        async Task<HttpResponseMessage> FailAsync()
        {
            sent.TrySetResult();
            await release.Task;
            return new(HttpStatusCode.ServiceUnavailable);
        }
    }

    private static Task ClickAsync(WorkItemEditorTestRenderer renderer, string label)
        => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == label),
            "onclick", new MouseEventArgs());

    private static ServiceProvider CreateServices(HttpClient http, ReviewPlanClipboard clipboard, TestAuthentication? authentication = null)
        => new ServiceCollection()
            .AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime>(clipboard)
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<AuthenticationStateProvider>(authentication ?? new TestAuthentication())
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();

    private sealed class TestAuthentication : AuthenticationStateProvider
    {
        public string Username { get; set; } = "retention-fixture";

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.Name, Username), new(ClaimTypes.Role, TenantUserRole.Owner.ToString())], "fixture"))));
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/retention");
    }

    private sealed class ReviewPlanClipboard : IJSRuntime
    {
        public List<string> Copies { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "contextHubDashboard.copyText")
            {
                Copies.Add((string)args![0]!);
            }

            return ValueTask.FromResult(default(TValue)!);
        }
    }

    private sealed class RetentionTransport : HttpMessageHandler
    {
        public List<MemoryDataRetentionRunRequest> Requests { get; } = [];
        public IReadOnlyList<MaintenanceRunResult> Runs { get; set; } = [];
        public Func<HttpRequestMessage, Task<HttpResponseMessage>?>? OverrideResponse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (OverrideResponse?.Invoke(request) is { } response) return await response;

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/maintenance/memory-data-retention/run")
            {
                var retention = (await request.Content!.ReadFromJsonAsync<MemoryDataRetentionRunRequest>(cancellationToken))!;
                Requests.Add(retention);
                if (retention.Mode is not (MemoryDataRetentionRunMode.Classify or MemoryDataRetentionRunMode.PreviewDelete))
                {
                    throw new InvalidOperationException("Dashboard must use a supported retention mode.");
                }

                return Json(Result(retention.Mode));
            }

            return request.RequestUri!.AbsolutePath switch
            {
                "/api/maintenance/status" => Json(new MaintenanceStatusResult(
                    MaintenancePhase.Inactive, false, string.Empty, string.Empty, null, null, null, null, string.Empty, 15, 0, [])),
                "/api/maintenance/runs" => Json(Runs),
                "/api/jobs" => Json(new PagedResult<JobListItemResult>([], 1, 25, 0)),
                _ => throw new InvalidOperationException($"Unexpected test request: {request.RequestUri.AbsolutePath}")
            };
        }

        private static MemoryDataRetentionRunResult Result(MemoryDataRetentionRunMode mode)
        {
            var now = DateTimeOffset.UtcNow;
            var candidate = new MemoryDataRetentionCandidateResult(CandidateId, Project, "Synthetic deletion candidate",
                MemoryType.Episode, MemoryStatus.Archived, 0.2m, 0.4m, now.AddDays(-400), 0, 0,
                MemoryRetentionRecommendedAction.Delete, ["archivedRetentionExpired"], []);
            return new MemoryDataRetentionRunResult(Guid.NewGuid(), now.AddDays(-365), 0, 0, 0, 0, 0, [Project],
                mode == MemoryDataRetentionRunMode.PreviewDelete, mode,
                new MemoryDataRetentionPolicyThresholds(365, 180, 0, 0, 0.55m, 0.70m, 50, 90, 20, 5000),
                1, 0, [candidate], [], [], [], now.AddSeconds(-1), now, "{}");
        }

        private static HttpResponseMessage Json<T>(T value) => new() { Content = JsonContent.Create(value) };
    }
}
