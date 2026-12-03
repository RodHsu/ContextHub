namespace Memory.Application;

public static class ManagedFileAssessmentEventCodes
{
    public const string Purpose = "security-assessment";
    public const string Applied = "SecurityAssessmentApplied";
    public const string ScannerUnavailable = "AssessmentScannerUnavailable";
    public const string ParserUnsupported = "AssessmentParserUnsupported";
}

public sealed record ManagedFileAssessmentMonitorResult(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    long AppliedCount,
    long ScannerUnavailableCount,
    long ParserUnsupportedCount);

public interface IManagedFileAssessmentMonitorStore
{
    Task<ManagedFileAssessmentMonitorResult> ReadAsync(
        Guid tenantId, string projectKey, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken);
}

public sealed class ManagedFileAssessmentMonitorService(
    IManagedFileAssessmentMonitorStore store,
    IRequestActorAccessor actorAccessor,
    TimeProvider timeProvider)
{
    public async Task<ManagedFileAssessmentMonitorResult> GetAsync(string? projectId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.SecurityManage);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        if (actor.TenantId is not Guid tenantId || tenantId == Guid.Empty ||
            actor.UserId is not Guid userId || userId == Guid.Empty)
            throw new UnauthorizedAccessException("An active tenant user is required.");

        var project = ProjectContext.Normalize(projectId);
        if (ProjectContext.IsShared(project) || ProjectContext.IsUser(project) ||
            ProjectContext.Matches(project, ProjectContext.DefaultProjectId) ||
            ProjectContext.Matches(project, ProjectContext.AllProjectIdsSentinel))
            throw new ArgumentException("An explicit project is required.", nameof(projectId));
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: false);

        var toUtc = timeProvider.GetUtcNow().ToUniversalTime();
        var fromUtc = toUtc.AddHours(-24);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var result = await store.ReadAsync(tenantId, ProjectContext.IdentityKey(project), fromUtc, toUtc, deadline.Token);
        deadline.Token.ThrowIfCancellationRequested();
        return result;
    }
}
