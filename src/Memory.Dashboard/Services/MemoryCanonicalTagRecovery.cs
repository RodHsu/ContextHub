using Memory.Application;

namespace Memory.Dashboard.Services;

public sealed record MemoryCanonicalTagSource(
    MemoryCanonicalTagTargetKind Kind, string ProjectId, Guid TargetId, int? KnownVersion = null)
{
    public static bool IsRegularProject(string projectId)
        => !string.IsNullOrWhiteSpace(projectId) && projectId != ProjectContext.AllProjectIdsSentinel &&
            !ProjectContext.Matches(projectId, ProjectContext.DefaultProjectId) &&
            !ProjectContext.IsShared(projectId) && !ProjectContext.IsUser(projectId);
}

public sealed class MemoryCanonicalTagRecovery
{
    private readonly Dictionary<(DashboardExportAccount, MemoryCanonicalTagTargetKind, string, Guid), MemoryCanonicalTagAssignmentRequest> _requests = [];

    public MemoryCanonicalTagAssignmentRequest? Find(DashboardExportAccount account, MemoryCanonicalTagSource source)
        => _requests.GetValueOrDefault((account, source.Kind, ProjectContext.IdentityKey(source.ProjectId), source.TargetId));

    public void Remember(DashboardExportAccount account, MemoryCanonicalTagTargetKind kind, MemoryCanonicalTagAssignmentRequest request)
        => _requests[(account, kind, ProjectContext.IdentityKey(request.ProjectId), request.TargetId)] = request;

    public void Forget(DashboardExportAccount account, MemoryCanonicalTagTargetKind kind, MemoryCanonicalTagAssignmentRequest request)
    {
        var key = (account, kind, ProjectContext.IdentityKey(request.ProjectId), request.TargetId);
        if (_requests.GetValueOrDefault(key) == request)
            _requests.Remove(key);
    }
}
