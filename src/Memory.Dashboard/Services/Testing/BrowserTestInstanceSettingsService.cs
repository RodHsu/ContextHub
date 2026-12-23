using System.Net;
using Memory.Application;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Memory.Dashboard.Services.Testing;

internal sealed class BrowserTestInstanceSettingsService(
    DashboardBrowserTestProfileAccessor profileAccessor,
    IPasswordHasher<object> passwordHasher,
    NavigationManager navigation,
    IOptions<DashboardOptions> dashboardOptions) : IInstanceSettingsService
{
    private const string BrowserTestAdminPassword = "ContextHub!123";
    private readonly string _adminPasswordHash = passwordHasher.HashPassword(new object(), BrowserTestAdminPassword);
    private InstanceSettingsSnapshot? _savedSettings;
    private bool _failNextRead;

    public Task<InstanceSettingsSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        if (UseRecoveryFixture() && _failNextRead)
        {
            _failNextRead = false;
            throw Unavailable();
        }

        return Task.FromResult(_savedSettings ?? CreateSnapshot());
    }

    public Task<InstanceSettingsSnapshot> UpdateAsync(InstanceSettingsUpdateRequest request, string updatedBy, CancellationToken cancellationToken)
    {
        DashboardInstanceSettingsService.Validate(request);
        var useRecovery = UseRecoveryFixture();
        if (useRecovery && request.DashboardAuth.SessionTimeoutMinutes == 61)
            throw Unavailable();

        var result = CreateSnapshot() with
        {
            Behavior = new InstanceBehaviorSettingsResult(
                request.Behavior.ConversationAutomationEnabled,
                request.Behavior.HostEventIngestionEnabled,
                request.Behavior.AgentSupplementalIngestionEnabled,
                request.Behavior.IdleThresholdMinutes,
                request.Behavior.PromotionMode,
                request.Behavior.ExcerptMaxLength,
                request.Behavior.DefaultProjectId,
                request.Behavior.DefaultQueryMode,
                request.Behavior.DefaultUseSummaryLayer,
                request.Behavior.SharedSummaryAutoRefreshEnabled,
                new DashboardSnapshotPollingSettingsResult(
                    request.Behavior.SnapshotPolling.StatusCoreSeconds,
                    request.Behavior.SnapshotPolling.EmbeddingRuntimeSeconds,
                    request.Behavior.SnapshotPolling.DependenciesHealthSeconds,
                    request.Behavior.SnapshotPolling.DockerHostSeconds,
                    request.Behavior.SnapshotPolling.DependencyResourcesSeconds,
                    request.Behavior.SnapshotPolling.RecentOperationsSeconds,
                    request.Behavior.SnapshotPolling.ResourceChartSeconds,
                    request.Behavior.SnapshotPolling.MemoryGraphIndexSeconds),
                request.Behavior.OverviewPollingSeconds,
                request.Behavior.MetricsPollingSeconds,
                request.Behavior.JobsPollingSeconds,
                request.Behavior.LogsPollingSeconds,
                request.Behavior.PerformancePollingSeconds),
            DashboardAuth = new InstanceDashboardAuthSettingsResult(
                request.DashboardAuth.AdminUsername,
                request.DashboardAuth.SessionTimeoutMinutes),
            SettingsRevision = 3,
            SettingsUpdatedAtUtc = DateTimeOffset.UtcNow
        };
        if (useRecovery || IsFixtureEnabled("settingsReadback"))
        {
            _savedSettings = result;
            _failNextRead = useRecovery;
        }

        return Task.FromResult(result);
    }

    private bool UseRecoveryFixture() => IsFixtureEnabled("settingsRecovery");

    private bool IsFixtureEnabled(string name)
    {
        try
        {
            return Uri.TryCreate(navigation.Uri, UriKind.Absolute, out var uri) &&
                QueryHelpers.ParseQuery(uri.Query).TryGetValue(name, out var value) && value == "true";
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static HttpRequestException Unavailable()
        => new("設定替身原始診斷 SETTINGS_FIXTURE_UNAVAILABLE", null, HttpStatusCode.ServiceUnavailable);

    public Task<InstanceSettingsSnapshot> ResetAsync(string updatedBy, CancellationToken cancellationToken)
        => Task.FromResult(CreateSnapshot() with
        {
            SettingsRevision = 0,
            SettingsUpdatedAtUtc = null
        });

    public Task<DashboardAuthenticationSettings> GetDashboardAuthenticationSettingsAsync(CancellationToken cancellationToken)
        => Task.FromResult(new DashboardAuthenticationSettings(
            "admin",
            _adminPasswordHash,
            480));

    private InstanceSettingsSnapshot CreateSnapshot()
    {
        var profile = profileAccessor.GetProfile();
        var dense = profile == DashboardBrowserTestProfile.Dense;

        return new InstanceSettingsSnapshot(
            "browser-test",
            dense ? "context-hub-dense" : "context-hub",
            "contexthub",
            "2026.04.13-test",
            DateTimeOffset.Parse("2026-04-13T02:15:00+00:00"),
            dense ? 5 : 2,
            IsFixtureEnabled("settingsNamedDates")
                ? new DateTimeOffset(2026, 12, 1, 0, 5, 21, TimeSpan.Zero)
                : DateTimeOffset.UtcNow.AddMinutes(-4),
            new InstanceBehaviorSettingsResult(
                ConversationAutomationEnabled: true,
                HostEventIngestionEnabled: true,
                AgentSupplementalIngestionEnabled: dense,
                IdleThresholdMinutes: dense ? 35 : 20,
                PromotionMode: dense ? "Automatic + Staged Review" : "Automatic",
                ExcerptMaxLength: dense ? 512 : 240,
                DefaultProjectId: dense ? "context-hub-dev-project-with-long-name" : ProjectContext.DefaultProjectId,
                DefaultQueryMode: dense ? MemoryQueryMode.CurrentPlusReferencedProjects : MemoryQueryMode.CurrentOnly,
                DefaultUseSummaryLayer: dense,
                SharedSummaryAutoRefreshEnabled: true,
                SnapshotPolling: new DashboardSnapshotPollingSettingsResult(
                    StatusCoreSeconds: IsFixtureEnabled("overviewRecovery") ? 300 : 5,
                    EmbeddingRuntimeSeconds: IsFixtureEnabled("runtimeRecovery") ? 300 : 5,
                    DependenciesHealthSeconds: 5,
                    DockerHostSeconds: 5,
                    DependencyResourcesSeconds: IsFixtureEnabled("monitoringRecovery") ? 300 : 5,
                    RecentOperationsSeconds: 5,
                    ResourceChartSeconds: 5,
                    MemoryGraphIndexSeconds: 15),
                OverviewPollingSeconds: 5,
                MetricsPollingSeconds: 5,
                JobsPollingSeconds: dashboardOptions.Value.Polling.JobsSeconds,
                LogsPollingSeconds: 5,
                PerformancePollingSeconds: 5),
            new InstanceDashboardAuthSettingsResult(
                dense ? "dashboard-admin-long-identifier" : "admin",
                480),
            new ConversationAutomationStatusResult(
                dense ? 12 : 0,
                dense ? 3 : 0,
                dense ? 1 : 0,
                string.Empty));
    }
}
