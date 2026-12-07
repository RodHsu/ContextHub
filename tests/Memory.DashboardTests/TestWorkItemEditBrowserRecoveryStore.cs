using System.Collections.Concurrent;
using Memory.Application;
using Memory.Dashboard.Services;

namespace Memory.DashboardTests;

internal sealed class TestWorkItemEditBrowserRecoveryStore : IWorkItemEditBrowserRecoveryStore
{
    private readonly ConcurrentDictionary<(string Identity, string Project, Guid Item), WorkItemEditRecoveryCheckpoint> _entries = new();
    public bool ReadUnavailable { get; set; }
    public bool LoseReservationResponse { get; set; }

    public Task<WorkItemEditRecoveryCheckpoint?> ReadAsync(string identity, string project, Guid workItemId, CancellationToken ct)
        => ReadUnavailable ? Task.FromException<WorkItemEditRecoveryCheckpoint?>(new IOException())
            : Task.FromResult(_entries.GetValueOrDefault((identity, ProjectContext.IdentityKey(project), workItemId)));

    public Task<WorkItemEditRecoveryCheckpoint?> ReserveAsync(WorkItemEditRecoveryCheckpoint checkpoint, CancellationToken ct)
    {
        var stored = _entries.GetOrAdd(Key(checkpoint), checkpoint);
        if (LoseReservationResponse) return Task.FromException<WorkItemEditRecoveryCheckpoint?>(new IOException());
        return Task.FromResult(ReferenceEquals(stored, checkpoint) ? null : stored);
    }

    public Task ClearAsync(WorkItemEditRecoveryCheckpoint checkpoint, CancellationToken ct)
    {
        _entries.TryRemove(new KeyValuePair<(string, string, Guid), WorkItemEditRecoveryCheckpoint>(Key(checkpoint), checkpoint));
        return Task.CompletedTask;
    }

    public Task EnsureCurrentIdentityAsync(string identity) => Task.CompletedTask;

    private static (string, string, Guid) Key(WorkItemEditRecoveryCheckpoint checkpoint)
        => (checkpoint.IdentityKey, ProjectContext.IdentityKey(checkpoint.ProjectId), checkpoint.WorkItemId);
}
