using System.Net;
using Memory.Application;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private const string ProjectDetailsSaveFixtureProject = "dashboard-test";
    private static readonly DateTimeOffset ProjectDetailsSaveFixtureAcknowledgedAt = new(2026, 12, 1, 0, 10, 9, TimeSpan.Zero);
    private static readonly ProjectInformationResult ProjectDetailsSaveFixtureOriginal = new(
        Guid.Parse("81001ac0-6eba-4a8b-87ae-e286d859cff1"), ProjectDetailsSaveFixtureProject,
        "Original synthetic project name", "Original synthetic project description.", ProjectDetailsSaveFixtureAcknowledgedAt.AddHours(-1));

    private DashboardExportAccount? _projectDetailsSaveFixtureAccount;
    private ProjectInformationResult? _projectDetailsSaveFixtureStored;
    private int _projectDetailsSaveFixtureWrites;
    private int _projectDetailsSaveFixturePostSaveReads;

    private string? ProjectDetailsSaveMode => IsFixtureEnabled("projectDetailsSave", "ack") ? "ack" :
        IsFixtureEnabled("projectDetailsSave", "unknown") ? "unknown" :
        IsFixtureEnabled("projectDetailsSave", "rejected") ? "rejected" :
        IsFixtureEnabled("projectDetailsSave", "missing") ? "missing" :
        IsFixtureEnabled("projectDetailsSave", "ack-missing") ? "ack-missing" :
        IsFixtureEnabled("projectDetailsSave", "existing-missing") ? "existing-missing" :
        IsFixtureEnabled("projectDetailsSave", "mismatch") ? "mismatch" :
        IsFixtureEnabled("projectDetailsSave", "newer") ? "newer" : null;

    private void EnsureProjectDetailsSaveFixtureAccount(string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ProjectContext.Matches(projectId, ProjectDetailsSaveFixtureProject) || account.SessionId is null ||
            (_projectDetailsSaveFixtureAccount is not null && _projectDetailsSaveFixtureAccount != account))
            throw new UnauthorizedAccessException();

        _projectDetailsSaveFixtureAccount ??= account;
    }

    private Task<ProjectInformationResult?> ReadProjectDetailsSaveFixtureAsync(
        string projectId, DashboardExportAccount account, string mode, CancellationToken cancellationToken)
    {
        EnsureProjectDetailsSaveFixtureAccount(projectId, account, cancellationToken);
        if (_projectDetailsSaveFixtureWrites > 1)
            throw new InvalidOperationException("A project write must not be repeated to verify the result.");

        if (mode == "missing" || (_projectDetailsSaveFixtureWrites > 0 && mode is "ack-missing" or "existing-missing"))
            return Task.FromResult<ProjectInformationResult?>(null);
        if (_projectDetailsSaveFixtureStored is not { } stored)
            return Task.FromResult<ProjectInformationResult?>(ProjectDetailsSaveFixtureOriginal);

        var readCount = ++_projectDetailsSaveFixturePostSaveReads;
        if (mode == "ack" && readCount == 1)
            throw new HttpRequestException("Synthetic project detail GET unavailable.", null, HttpStatusCode.ServiceUnavailable);
        if (mode == "ack" && readCount == 2)
            return Task.FromResult<ProjectInformationResult?>(stored with { UpdatedAt = ProjectDetailsSaveFixtureAcknowledgedAt.AddMicroseconds(-1) });
        if (mode == "ack" && readCount == 3)
            return Task.FromResult<ProjectInformationResult?>(stored with
            {
                Description = "Different data in the same timestamp bucket.",
                UpdatedAt = ProjectDetailsSaveFixtureAcknowledgedAt
            });
        if (mode == "newer" && readCount == 2)
            throw new HttpRequestException("Synthetic project details unavailable when starting the new edit.", null, HttpStatusCode.ServiceUnavailable);
        if (mode == "newer")
            return Task.FromResult<ProjectInformationResult?>(stored with
            {
                DisplayName = readCount == 1 ? "Later authoritative project name" : "Fresh project name before restarting edit",
                Description = readCount == 1 ? "Later authoritative project description." : "Fresh project description before restarting edit.",
                UpdatedAt = ProjectDetailsSaveFixtureAcknowledgedAt.AddMinutes(readCount == 1 ? 2 : 3)
            });

        return Task.FromResult<ProjectInformationResult?>(stored with
        {
            UpdatedAt = mode == "ack" ? ProjectDetailsSaveFixtureAcknowledgedAt : ProjectDetailsSaveFixtureAcknowledgedAt.AddMinutes(1)
        });
    }

    private Task<ProjectInformationResult> SaveProjectDetailsFixtureAsync(
        ProjectInformationUpdateRequest request, DashboardExportAccount account, string mode, CancellationToken cancellationToken)
    {
        EnsureProjectDetailsSaveFixtureAccount(request.ProjectId, account, cancellationToken);
        if (++_projectDetailsSaveFixtureWrites != 1)
            throw new InvalidOperationException("Only one explicit project write is expected.");

        if (mode == "rejected")
            throw new HttpRequestException("Synthetic request rejected before writing.", null, HttpStatusCode.BadRequest);
        if (mode is "missing" or "existing-missing")
            throw new HttpRequestException("Synthetic project rejected before write, but transport result is unknown.", null, HttpStatusCode.ServiceUnavailable);
        if (mode == "mismatch")
            return Task.FromResult(ProjectDetailsSaveFixtureOriginal);

        var acknowledged = ProjectDetailsSaveFixtureOriginal with
        {
            DisplayName = request.DisplayName?.Trim() ?? ProjectDetailsSaveFixtureProject,
            Description = request.Description?.Trim() ?? string.Empty,
            UpdatedAt = ProjectDetailsSaveFixtureAcknowledgedAt.AddTicks(7)
        };
        _projectDetailsSaveFixtureStored = acknowledged;
        if (mode == "unknown")
            throw new HttpRequestException("Synthetic project response lost after write.", null, HttpStatusCode.ServiceUnavailable);

        return Task.FromResult(acknowledged);
    }
}
