using Memory.Application;
using Memory.Domain;

namespace Memory.McpServer;

internal static class TenantMembershipReadEndpoints
{
    public static void MapTenantMembershipReads(this RouteGroupBuilder security)
    {
        security.MapGet("/tenants", async (
            HttpContext context,
            IRequestActorAccessor actorAccessor,
            ITenantSecurityService service,
            bool? includeArchived,
            int? limit,
            CancellationToken cancellationToken) =>
        {
            var actor = actorAccessor.Current;
            if (!HasTenantManagementRole(actor))
                return Results.Forbid();

            var tenantId = IsDirectBootstrapRead(context, actor) ? null : actor.TenantId;
            var result = await service.ListTenantsAsync(tenantId, includeArchived ?? false, limit ?? 100, cancellationToken);
            return Results.Ok(result);
        });

        security.MapGet("/tenants/{tenantId:guid}/users", async (
            HttpContext context,
            IRequestActorAccessor actorAccessor,
            ITenantSecurityService service,
            Guid tenantId,
            bool? includeArchived,
            CancellationToken cancellationToken) =>
        {
            var actor = actorAccessor.Current;
            if (!HasTenantManagementRole(actor) || (actor.TenantId != tenantId && !IsDirectBootstrapRead(context, actor)))
                return Results.Forbid();

            var result = await service.ListUsersAsync(tenantId, includeArchived ?? false, cancellationToken);
            return Results.Ok(result);
        });
    }

    private static bool HasTenantManagementRole(ContextHubRequestActor actor)
        => actor.IsAuthenticated && actor.HasUser && actor.Role is TenantUserRole.Owner or TenantUserRole.Admin;

    private static bool IsDirectBootstrapRead(HttpContext context, ContextHubRequestActor actor)
        => !actor.IsInteractiveUser &&
            actor.HasScope(SecurityScopes.SecurityManage) &&
            context.User.HasClaim(ContextHubAuthentication.BootstrapCredentialClaim, "true");
}
