using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Identity;

namespace Memory.McpServer;

internal static class TenantMembershipEndpoints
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

            var tenantId = GetTenantScope(context, actor);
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
            if (!HasTenantManagementRole(actor) || (GetTenantScope(context, actor) is Guid scope && scope != tenantId))
                return Results.Forbid();

            var result = await service.ListUsersAsync(tenantId, includeArchived ?? false, cancellationToken);
            return Results.Ok(result);
        });
    }

    public static void MapTenantMembershipWrites(this RouteGroupBuilder security)
    {
        security.MapPost("/tenants/{tenantId:guid}/users", async (
            HttpContext context,
            IRequestActorAccessor actorAccessor,
            ITenantSecurityService service,
            IPasswordHasher<object> passwordHasher,
            IConfiguration configuration,
            Guid tenantId,
            TenantUserCreateBody request,
            CancellationToken cancellationToken) =>
        {
            var actor = actorAccessor.Current;
            if (!HasTenantManagementRole(actor))
                return Results.Forbid();

            var tenantScope = GetTenantScope(context, actor);
            if (tenantScope is Guid scope &&
                (scope != tenantId || configuration.GetValue<bool>("ContextHub:Security:TenantInvitationsEnabled")))
            {
                return Results.Forbid();
            }

            try
            {
                var passwordHash = string.IsNullOrWhiteSpace(request.Password)
                    ? string.Empty
                    : passwordHasher.HashPassword(new object(), request.Password);
                var result = await service.CreateUserAsync(tenantScope, new(
                    tenantId, request.Username, request.DisplayName, request.Email, request.Role, passwordHash), cancellationToken);
                return Results.Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["user"] = [ex.Message] });
            }
        });

        security.MapPatch("/users/{userId:guid}", async (
            HttpContext context,
            IRequestActorAccessor actorAccessor,
            ITenantSecurityService service,
            IPasswordHasher<object> passwordHasher,
            Guid userId,
            TenantUserUpdateBody request,
            CancellationToken cancellationToken) =>
        {
            var actor = actorAccessor.Current;
            if (!HasTenantManagementRole(actor))
                return Results.Forbid();

            try
            {
                var passwordHash = request.Password is null
                    ? null
                    : string.IsNullOrWhiteSpace(request.Password)
                        ? string.Empty
                        : passwordHasher.HashPassword(new object(), request.Password);
                var result = await service.UpdateUserAsync(GetTenantScope(context, actor), userId, new(
                    request.DisplayName, request.Email, request.Role, request.Status, passwordHash), cancellationToken);
                return Results.Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["user"] = [ex.Message] });
            }
        });
    }

    private static bool HasTenantManagementRole(ContextHubRequestActor actor)
        => actor.IsAuthenticated && actor.HasUser && actor.Role is TenantUserRole.Owner or TenantUserRole.Admin;

    private static Guid? GetTenantScope(HttpContext context, ContextHubRequestActor actor)
        => !actor.IsInteractiveUser &&
            actor.HasScope(SecurityScopes.SecurityManage) &&
            context.User.HasClaim(ContextHubAuthentication.BootstrapCredentialClaim, "true")
                ? null
                : actor.TenantId;
}
