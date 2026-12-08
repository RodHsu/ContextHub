using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed record ContextHubRequestActor(
    Guid? TenantId,
    Guid? UserId,
    string Username,
    TenantUserRole? Role,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<string> AllowedProjectIds,
    bool IsAuthenticated,
    bool IsServiceActor = false,
    bool IsInteractiveUser = false,
    string AuthenticationSessionId = "",
    IReadOnlyList<string>? DeniedReadProjectIds = null,
    IReadOnlyList<string>? DeniedWriteProjectIds = null)
{
    public static ContextHubRequestActor Unrestricted { get; } = new(
        null,
        null,
        string.Empty,
        null,
        [],
        [],
        false);

    public bool HasUser => TenantId.HasValue && UserId.HasValue;

    public bool IsAdmin =>
        Role is TenantUserRole.Owner or TenantUserRole.Admin ||
        HasScope(SecurityScopes.SecurityManage);

    public bool HasScope(string scope)
        => Scopes.Any(value => string.Equals(value, scope, StringComparison.OrdinalIgnoreCase));
}

public static class SecurityScopes
{
    public const string MemoryRead = "memory:read";
    public const string MemoryWrite = "memory:write";
    public const string PreferencesRead = "preferences:read";
    public const string PreferencesWrite = "preferences:write";
    public const string TokenManage = "token:manage";
    public const string SecurityManage = "security:manage";
    public const string DashboardActAs = "dashboard:act-as";
    public const string LogsRead = "logs:read";
    public const string AgentConnectivityWrite = "agent-connectivity:write";
    public const string GovernanceTrackerManage = "governance:tracker-manage";
    public const string ScheduledGovernance = "governance:scheduled";
    public const string InternalRetentionDelete = "internal:retention-delete";
    public const string SkillsRead = "skills:read";
    public const string SkillsExecute = "skills:execute";
    public const string SkillsManage = "skills:manage";
    public const string SkillsPublish = "skills:publish";
    public const string SkillsSecurity = "skills:security";
    public const string SkillsBind = "skills:bind";
    public const string SkillsReindex = "skills:reindex";
    public const string AgentExecutionsRead = "agent-executions:read";
    public const string AgentExecutionsClaim = "agent-executions:claim";
    public const string AgentExecutionsWrite = "agent-executions:write";
    public const string AgentExecutionsManage = "agent-executions:manage";
    public const string SecretsRead = "secrets:read";
    public const string SecretsUse = "secrets:use";
    public const string SecretsManage = "secrets:manage";
}

public static class ActorAuthorization
{
    public static bool IsTenantManagementRole(TenantUserRole? role)
        => role is TenantUserRole.Owner or TenantUserRole.Admin;

    public static async Task<ContextHubRequestActor> BindMemberProjectGrantsAsync(
        ContextHubRequestActor actor, IApplicationDbContext dbContext, CancellationToken cancellationToken)
    {
        if (actor.Role != TenantUserRole.Member || actor.TenantId is not { } tenantId)
            return actor;

        var denied = await dbContext.TenantProjectGrants.AsNoTracking()
            .Where(grant => grant.TenantId == tenantId && (!grant.CanRead || !grant.CanWrite))
            .Select(grant => new { grant.ProjectId, grant.CanRead })
            .ToArrayAsync(cancellationToken);
        return actor with
        {
            DeniedReadProjectIds = denied.Where(grant => !grant.CanRead).Select(grant => grant.ProjectId).ToArray(),
            DeniedWriteProjectIds = denied.Select(grant => grant.ProjectId).ToArray()
        };
    }

    public static void EnsureAuthenticatedUser(ContextHubRequestActor actor)
    {
        if (!actor.IsAuthenticated)
        {
            throw new UnauthorizedAccessException("Authentication is required.");
        }

        if (!actor.HasUser)
        {
            throw new UnauthorizedAccessException("Authenticated requests must resolve to a tenant user.");
        }
    }

    public static void EnsureScopeAllowed(ContextHubRequestActor actor, string scope)
    {
        EnsureAuthenticatedUser(actor);
        if (!actor.HasScope(scope))
        {
            throw new UnauthorizedAccessException($"Scope '{scope}' is required.");
        }
    }

    public static void EnsureAdminOrScopeAllowed(ContextHubRequestActor actor, string scope)
    {
        EnsureAuthenticatedUser(actor);
        if (!actor.IsAdmin && !actor.HasScope(scope))
        {
            throw new UnauthorizedAccessException($"Admin role or scope '{scope}' is required.");
        }
    }

    public static bool IsProjectAllowed(ContextHubRequestActor actor, string projectId, bool write)
    {
        if (!actor.HasUser)
        {
            return true;
        }

        if (actor.DeniedReadProjectIds?.Contains(projectId, ProjectContext.IdentityComparer) == true ||
            (write && actor.DeniedWriteProjectIds?.Contains(projectId, ProjectContext.IdentityComparer) == true))
        {
            return false;
        }

        return ProjectContext.IsShared(projectId) || ProjectContext.IsUser(projectId) || actor.AllowedProjectIds.Count == 0 ||
            actor.AllowedProjectIds.Contains(projectId, ProjectContext.IdentityComparer);
    }

    public static void EnsureProjectAllowed(ContextHubRequestActor actor, string projectId, bool write)
    {
        if (IsProjectAllowed(actor, projectId, write))
        {
            return;
        }

        throw new UnauthorizedAccessException(write
            ? $"Project '{projectId}' is not writable for the current token."
            : $"Project '{projectId}' is not readable for the current token.");
    }

    public static void EnsureProjectsAllowed(ContextHubRequestActor actor, IReadOnlyList<string> projectIds, bool write)
    {
        foreach (var projectId in projectIds)
        {
            EnsureProjectAllowed(actor, projectId, write);
        }
    }
}

public static class ActorDataScope
{
    public static IQueryable<SourceConnection> ForActor(this IQueryable<SourceConnection> query, ContextHubRequestActor actor)
        => actor.HasUser
            ? query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : query;

    public static IQueryable<GovernanceFinding> ForActor(this IQueryable<GovernanceFinding> query, ContextHubRequestActor actor)
        => actor.HasUser
            ? query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : query;

    public static IQueryable<EvaluationSuite> ForActor(this IQueryable<EvaluationSuite> query, ContextHubRequestActor actor)
        => actor.HasUser
            ? query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : query;

    public static IQueryable<SuggestedAction> ForActor(this IQueryable<SuggestedAction> query, ContextHubRequestActor actor)
        => actor.HasUser
            ? query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : query;

    public static IQueryable<MemoryItem> ForActor(this IQueryable<MemoryItem> query, ContextHubRequestActor actor)
        => actor.HasUser
            ? query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : query;

    public static IQueryable<MemoryJob> ForActor(this IQueryable<MemoryJob> query, ContextHubRequestActor actor)
        => actor.HasUser
            ? query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : query;
}

public interface IRequestActorAccessor
{
    ContextHubRequestActor Current { get; set; }
}

public sealed class RequestActorAccessor : IRequestActorAccessor
{
    private static readonly AsyncLocal<ContextHubRequestActor?> CurrentActor = new();

    public ContextHubRequestActor Current
    {
        get => CurrentActor.Value ?? ContextHubRequestActor.Unrestricted;
        set => CurrentActor.Value = value;
    }
}
