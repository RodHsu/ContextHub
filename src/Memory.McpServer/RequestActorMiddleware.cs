using System.Security.Claims;
using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.McpServer;

internal static class ContextHubActAsHeaders
{
    public const string TenantId = "X-ContextHub-Act-As-TenantId";
    public const string UserId = "X-ContextHub-Act-As-UserId";
    public const string Username = "X-ContextHub-Act-As-Username";
    public const string DashboardSessionId = "X-ContextHub-Act-As-Dashboard-Session-Id";
}

internal sealed record DashboardCookieSessionBinding(bool Required);

internal sealed class RequestActorMiddleware(RequestDelegate next)
{
    private static readonly HashSet<string> DelegatedMemberScopes = new(StringComparer.OrdinalIgnoreCase)
    {
        SecurityScopes.MemoryRead,
        SecurityScopes.MemoryWrite,
        SecurityScopes.PreferencesRead,
        SecurityScopes.PreferencesWrite,
        SecurityScopes.TokenManage
    };

    private static readonly HashSet<string> PrivilegedMemberScopes = new(StringComparer.OrdinalIgnoreCase)
    {
        SecurityScopes.SecurityManage,
        SecurityScopes.DashboardActAs,
        SecurityScopes.GovernanceTrackerManage,
        SecurityScopes.ScheduledGovernance,
        SecurityScopes.InternalRetentionDelete
    };

    public async Task InvokeAsync(HttpContext context, IRequestActorAccessor actorAccessor, IApplicationDbContext dbContext)
    {
        if (IsHealthCheck(context.Request.Path))
        {
            await next(context);
            return;
        }

        var previousActor = actorAccessor.Current;
        actorAccessor.Current = await ResolveActorAsync(context, dbContext);
        try
        {
            if (context.Response.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
            {
                return;
            }

            await next(context);
        }
        finally
        {
            actorAccessor.Current = previousActor;
        }
    }

    private static async Task<ContextHubRequestActor> ResolveActorAsync(HttpContext context, IApplicationDbContext dbContext)
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return ContextHubRequestActor.Unrestricted;
        }

        var tokenActor = BuildTokenActor(context.User);
        if (!HasActAsHeaders(context))
        {
            return await BindMemberProjectGrantsAsync(tokenActor, dbContext, context.RequestAborted);
        }

        if (!tokenActor.HasScope(SecurityScopes.DashboardActAs) ||
            !Guid.TryParse(context.Request.Headers[ContextHubActAsHeaders.TenantId].FirstOrDefault(), out var tenantId) ||
            !Guid.TryParse(context.Request.Headers[ContextHubActAsHeaders.UserId].FirstOrDefault(), out var userId))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return tokenActor;
        }

        var sessionId = tokenActor.AuthenticationSessionId;
        if (context.GetEndpoint()?.Metadata.GetMetadata<DashboardCookieSessionBinding>() is { } binding)
        {
            context.Response.Headers.CacheControl = "no-store";
            var claimedSession = context.Request.Headers[ContextHubActAsHeaders.DashboardSessionId];
            if (claimedSession.Count == 0 && !binding.Required)
            {
                sessionId = string.Empty;
            }
            else if (!context.User.HasClaim(ContextHubAuthentication.DashboardServiceClaim, "true") ||
                claimedSession.Count != 1 || !Guid.TryParseExact(claimedSession[0], "D", out var cookieSession) ||
                cookieSession == Guid.Empty)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return tokenActor;
            }
            else
            {
                sessionId = $"dashboard:{cookieSession:D}";
            }
        }

        var user = await dbContext.TenantUsers
            .AsNoTracking()
            .Include(x => x.Tenant)
            .FirstOrDefaultAsync(
                x => x.Id == userId &&
                     x.TenantId == tenantId &&
                     x.Status == TenantUserStatus.Active &&
                     x.Tenant!.Status == TenantStatus.Active,
                context.RequestAborted);

        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return tokenActor;
        }

        var scopes = ActorAuthorization.IsTenantManagementRole(user.Role)
            ? tokenActor.Scopes
            : tokenActor.Scopes.Where(DelegatedMemberScopes.Contains).ToArray();

        var delegated = new ContextHubRequestActor(
            user.TenantId,
            user.Id,
            user.Username,
            user.Role,
            scopes,
            tokenActor.AllowedProjectIds,
            true,
            IsServiceActor: false,
            IsInteractiveUser: true,
            AuthenticationSessionId: sessionId);
        return await BindMemberProjectGrantsAsync(delegated, dbContext, context.RequestAborted);
    }

    private static async Task<ContextHubRequestActor> BindMemberProjectGrantsAsync(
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

    private static ContextHubRequestActor BuildTokenActor(ClaimsPrincipal user)
    {
        Guid.TryParse(user.FindFirstValue(ContextHubAuthentication.TenantIdClaim), out var tenantId);
        Guid.TryParse(user.FindFirstValue(ContextHubAuthentication.UserIdClaim), out var userId);
        Enum.TryParse<TenantUserRole>(user.FindFirstValue(ClaimTypes.Role), out var role);
        var scopes = user.FindAll(ContextHubAuthentication.ScopeClaim).Select(claim => claim.Value);
        if (role == TenantUserRole.Member)
            scopes = scopes.Where(scope => !PrivilegedMemberScopes.Contains(scope));
        var authenticationSessionId = user.FindFirstValue(ContextHubAuthentication.TokenIdClaim) ?? string.Empty;
        return new ContextHubRequestActor(
            tenantId == Guid.Empty ? null : tenantId,
            userId == Guid.Empty ? null : userId,
            user.FindFirstValue(ContextHubAuthentication.UsernameClaim) ?? string.Empty,
            role,
            scopes.ToArray(),
            user.FindAll(ContextHubAuthentication.ProjectClaim).Select(x => x.Value).ToArray(),
            true,
            AuthenticationSessionId: authenticationSessionId);
    }

    private static bool HasActAsHeaders(HttpContext context)
        => context.Request.Headers.ContainsKey(ContextHubActAsHeaders.TenantId) ||
           context.Request.Headers.ContainsKey(ContextHubActAsHeaders.UserId) ||
           context.Request.Headers.ContainsKey(ContextHubActAsHeaders.Username) ||
           context.Request.Headers.ContainsKey(ContextHubActAsHeaders.DashboardSessionId);

    private static bool IsHealthCheck(PathString path)
        => path.StartsWithSegments("/health/live", StringComparison.OrdinalIgnoreCase) ||
           path.StartsWithSegments("/health/ready", StringComparison.OrdinalIgnoreCase);
}
