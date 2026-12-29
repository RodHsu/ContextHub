using System.Net;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private int _sourceRecoveryEnqueues;
    private int _sourceRecoveryReadFailures;
    private int _sourceCatalogFixtureReads;
    private int _sourceDateProjectionReads;
    private readonly TaskCompletionSource _sourceRecoverySelection = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _sourceSaveSelection = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SourceConnectionResult? _savedSourceFixture;

    private static readonly Lazy<SourceConnectionResult[]> SourceLoadRows = new(() =>
    {
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var longToken = new string('W', 140);
        return Enumerable.Range(1, 500).Select(index =>
            new SourceConnectionResult(
                Guid.Parse($"78540000-0000-0000-0000-{index:000000000000}"),
                ProjectContext.DefaultProjectId,
                $"LOAD-SOURCE-{index:000} 合成來源 / Synthetic source {longToken}",
                SourceKind.LocalRepo,
                index % 2 == 0,
                $"{{\"rootPath\":\"/isolated-browser-fixtures/LOAD-SOURCE-DETAIL-{index:000}-{longToken}\"}}",
                false,
                $"synthetic-cursor-{index:000}",
                index % 2 == 0 ? start : null,
                start.AddMinutes(-index),
                start))
            .ToArray();
    });

    private bool IsSourceLoadFixture()
        => _environment.IsEnvironment("Testing") &&
           Uri.TryCreate(_navigation.Uri, UriKind.Absolute, out var uri) &&
           QueryHelpers.ParseQuery(uri.Query).TryGetValue("sourceLoad", out var setting) &&
           setting.ToString() == "500";

    private IReadOnlyList<SourceConnectionResult> ListSourceLoadFixture(SourceListRequest request)
    {
        var projectDates = IsFixtureEnabled("sourceDateProjection");
        var refreshedDates = projectDates && Interlocked.Increment(ref _sourceDateProjectionReads) > 1;
        return SourceLoadRows.Value
            .Select(row => _savedSourceFixture is { } saved && saved.Id == row.Id ? saved : row)
            .Select(row => projectDates && row.Id == SourceLoadRows.Value[^1].Id
                ? row with { HasSecret = true, UpdatedAt = refreshedDates ? row.UpdatedAt.AddHours(2) : row.UpdatedAt }
                : row)
            .Where(row => ProjectContext.Matches(row.ProjectId, request.ProjectId))
            .Where(row => request.Enabled is null || row.Enabled == request.Enabled)
            .Where(row => request.SourceKind is null || row.SourceKind == request.SourceKind)
            .ToArray();
    }

    private bool IsSourceRecoveryFixture()
        => IsSourceLoadFixture() && QueryHelpers.ParseQuery(new Uri(_navigation.Uri).Query).ContainsKey("sourceRecovery");

    private Task<IReadOnlyList<SourceConnectionResult>> ReadSourceCatalogFixtureAsync(SourceListRequest request)
        => Interlocked.Increment(ref _sourceCatalogFixtureReads) switch
        {
            1 or 3 => Task.FromException<IReadOnlyList<SourceConnectionResult>>(SourceRecoveryUnavailable()),
            2 => Task.FromResult<IReadOnlyList<SourceConnectionResult>>([]),
            5 => Task.FromException<IReadOnlyList<SourceConnectionResult>>(new HttpRequestException(null, null, HttpStatusCode.Forbidden)),
            _ => Task.FromResult(ListSourceLoadFixture(request))
        };

    private async Task<EnqueueSourceSyncResult> EnqueueSourceRecoveryFixtureAsync(Guid id, SourceSyncRequest request, CancellationToken cancellationToken)
    {
        if (id != SourceLoadRows.Value[^1].Id || request.SourceConnectionId != id || request.ProjectId != ProjectContext.DefaultProjectId)
            throw new HttpRequestException(null, null, HttpStatusCode.BadRequest);

        var attempt = Interlocked.Increment(ref _sourceRecoveryEnqueues);
        if (attempt == 2)
            throw new HttpRequestException(null, null, HttpStatusCode.Conflict);
        if (attempt > 2)
            throw SourceRecoveryUnavailable();

        await _sourceRecoverySelection.Task.WaitAsync(TimeSpan.FromSeconds(12), cancellationToken);
        Interlocked.Exchange(ref _sourceRecoveryReadFailures, 1);
        return new EnqueueSourceSyncResult(Guid.Parse("78549999-0000-0000-0000-000000000500"), MemoryJobStatus.Pending);
    }

    private async Task<SourceConnectionResult> SaveSourceRecoveryFixtureAsync(SourceConnectionUpdateRequest request, CancellationToken cancellationToken)
    {
        var source = SourceLoadRows.Value[^1];
        if (request.Id != source.Id || request.ProjectId != source.ProjectId)
            throw new HttpRequestException(null, null, HttpStatusCode.BadRequest);

        await _sourceSaveSelection.Task.WaitAsync(TimeSpan.FromSeconds(12), cancellationToken);
        return _savedSourceFixture = source with { Name = request.Name ?? source.Name };
    }

    private void ReleaseSourceRecoveryOperation(Guid selectedId)
    {
        if (!IsSourceRecoveryFixture()) return;

        if (selectedId == SourceLoadRows.Value[497].Id)
            _sourceRecoverySelection.TrySetResult();
        if (selectedId == SourceLoadRows.Value[496].Id)
            _sourceSaveSelection.TrySetResult();
    }

    private static HttpRequestException SourceRecoveryUnavailable() => new(null, null, HttpStatusCode.ServiceUnavailable);
}
