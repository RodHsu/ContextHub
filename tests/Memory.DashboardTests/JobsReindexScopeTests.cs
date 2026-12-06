using System.Net.Http.Json;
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
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();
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

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/jobs");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private sealed class JobsTransport : HttpMessageHandler
    {
        public List<EnqueueReindexRequest> ReindexRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/jobs/reindex")
            {
                ReindexRequests.Add((await request.Content!.ReadFromJsonAsync<EnqueueReindexRequest>(cancellationToken))!);
                return Json(new EnqueueReindexResult(Guid.NewGuid(), MemoryJobStatus.Pending));
            }

            return request.RequestUri!.AbsolutePath switch
            {
                "/api/maintenance/status" => Json(new MaintenanceStatusResult(
                    MaintenancePhase.Inactive, false, string.Empty, string.Empty, null, null, null, null, string.Empty, 15, 0, [])),
                "/api/maintenance/runs" => Json(Array.Empty<MaintenanceRunResult>()),
                "/api/jobs" => Json(new PagedResult<JobListItemResult>([], 1, 25, 0)),
                _ => throw new InvalidOperationException($"Unexpected test request: {request.RequestUri.AbsolutePath}")
            };
        }

        private static HttpResponseMessage Json<T>(T value) => new() { Content = JsonContent.Create(value) };
    }
}
