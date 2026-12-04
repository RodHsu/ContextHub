using Memory.Application;

namespace Memory.McpServer;

internal static class PersonalMfaEndpoints
{
    public static void MapPersonalMfaEndpoints(this RouteGroupBuilder stepUp)
    {
        var personal = stepUp.MapGroup("/mfa/personal")
            .WithMetadata(new DashboardCookieSessionBinding(Required: true));
        personal.MapPersonalTotpEndpoints();
        personal.MapPersonalWebAuthnEndpoints();
        personal.MapPersonalRecoveryCodeEndpoints();
    }

    public static bool IsDashboardCookieActor(HttpContext context, ContextHubRequestActor actor)
        => context.User.HasClaim(ContextHubAuthentication.DashboardServiceClaim, "true") &&
            actor.HasUser && actor.IsInteractiveUser && !actor.IsServiceActor &&
            actor.AuthenticationSessionId?.StartsWith("dashboard:", StringComparison.Ordinal) == true;
}
