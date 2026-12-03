namespace Memory.Application;

public sealed class ManagedFileUsageResult
{
    public long ReadyObjectCount { get; init; }
    public long ReadyObjectPlaintextBytes { get; init; }
    public long LiveVersionCount { get; init; }
    public long LiveVersionLogicalBytes { get; init; }
    public long ActiveUploadCount { get; init; }
    public long ActiveUploadDeclaredBytes { get; init; }
    public long ActiveUploadReceivedBytes { get; init; }
    public long PendingPrimaryDeletionObjectCount { get; init; }
    public long PendingPrimaryDeletionPlaintextBytes { get; init; }
    public long PrimaryDeletedObjectCount { get; init; }
    public long PrimaryDeletedPlaintextBytes { get; init; }
}

public interface IManagedFileUsageStore
{
    Task<ManagedFileUsageResult> ReadAsync(
        Guid tenantId, string? projectKey, string[] allowedProjectKeys, DateTimeOffset now, CancellationToken cancellationToken);
}

public sealed class ManagedFileUsageService(
    IManagedFileUsageStore store,
    IRequestActorAccessor actorAccessor,
    TimeProvider timeProvider)
{
    public Task<ManagedFileUsageResult> GetAsync(string? projectId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.SecurityManage);

        var selection = projectId?.Trim();
        var projectKey = string.IsNullOrEmpty(selection) || ProjectContext.Matches(selection, ProjectContext.AllProjectIdsSentinel)
            ? null
            : ProjectContext.IdentityKey(selection);
        var allowedKeys = ProjectContext.IdentityKeys(actor.AllowedProjectIds);
        if (projectKey is not null && allowedKeys.Length > 0 && !allowedKeys.Contains(projectKey, StringComparer.Ordinal))
            throw new UnauthorizedAccessException("The selected project is outside the current credential's scope.");

        return store.ReadAsync(actor.TenantId!.Value, projectKey, allowedKeys, timeProvider.GetUtcNow(), cancellationToken);
    }
}
