using System.Collections.Concurrent;
using Memory.Application;

namespace Memory.Dashboard.Services;

// Scoped to one Dashboard circuit. Only the metadata required to recover an exact receipt is retained.
internal sealed class WorkItemEditRecoveryJournal
{
    private readonly ConcurrentDictionary<BindingKey, WorkItemEditRecoveryCheckpoint> _pending = new();

    public WorkItemEditRecoveryCheckpoint? Find(string identity, string project, Guid workItemId)
        => _pending.GetValueOrDefault(new(identity, ProjectContext.IdentityKey(project), workItemId));

    public WorkItemEditRecoveryCheckpoint Remember(WorkItemEditRecoveryCheckpoint checkpoint)
        => _pending.GetOrAdd(Key(checkpoint), checkpoint);

    public void Forget(WorkItemEditRecoveryCheckpoint checkpoint)
        => _pending.TryRemove(new KeyValuePair<BindingKey, WorkItemEditRecoveryCheckpoint>(Key(checkpoint), checkpoint));

    private static BindingKey Key(WorkItemEditRecoveryCheckpoint checkpoint)
        => new(checkpoint.IdentityKey, ProjectContext.IdentityKey(checkpoint.ProjectId), checkpoint.WorkItemId);

    private readonly record struct BindingKey(string Identity, string Project, Guid WorkItemId);
}
