using Memory.Application;

namespace Memory.McpServer;

internal static class PersonalTotpEndpoints
{
    private const string EnrollmentPurpose = "mfa:totp:enroll";
    private const string ResourceType = "User";

    public static void MapPersonalTotpEndpoints(this RouteGroupBuilder stepUp)
    {
        var personalTotp = stepUp.MapGroup("/mfa/personal/totp")
            .WithMetadata(new DashboardCookieSessionBinding(Required: true));
        personalTotp.MapPost("/start", StartAsync);
        personalTotp.MapPost("/confirm", ConfirmAsync);
    }

    private static async Task<IResult> StartAsync(PersonalTotpStartBody request, HttpContext context,
        IRequestActorAccessor actors, IStepUpAuthenticationService stepUp, IMultiFactorAuthenticationService mfa)
    {
        context.Response.Headers.CacheControl = "no-store";
        var actor = actors.Current;
        if (!IsDashboardCookieActor(context, actor)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (string.IsNullOrEmpty(request.Password)) return Results.BadRequest();

        var resourceId = actor.UserId!.Value.ToString("D");
        StepUpAssertionResult assertion;
        try
        {
            assertion = await stepUp.CreatePasswordAssertionAsync(
                new(request.Password, EnrollmentPurpose, ResourceType, resourceId, MaxUses: 1), context.RequestAborted);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await mfa.StartTotpEnrollmentAsync(
                new(new StepUpProof(assertion.AssertionId, assertion.Nonce, assertion.Revision)), context.RequestAborted);
            var expiresAt = assertion.ExpiresAt < result.ExpiresAt ? assertion.ExpiresAt : result.ExpiresAt;
            return Results.Ok(new { result.FactorId, result.Secret, ExpiresAt = expiresAt });
        }
        catch (StepUpRequiredException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    private static async Task<IResult> ConfirmAsync(PersonalTotpConfirmBody request, HttpContext context,
        IRequestActorAccessor actors, IMultiFactorAuthenticationService mfa)
    {
        context.Response.Headers.CacheControl = "no-store";
        var actor = actors.Current;
        if (!IsDashboardCookieActor(context, actor)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request.FactorId == Guid.Empty || request.Code is not { Length: 6 } || !request.Code.All(char.IsAsciiDigit))
            return Results.BadRequest();

        try
        {
            var result = await mfa.ConfirmTotpEnrollmentAsync(new(
                request.FactorId, request.Code, EnrollmentPurpose, ResourceType, actor.UserId!.Value.ToString("D"), MaxUses: 1),
                context.RequestAborted);
            return Results.Ok(new { result.RecoveryCodes });
        }
        catch (MfaAuthorityStaleException)
        {
            return Results.Conflict();
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
    }

    private static bool IsDashboardCookieActor(HttpContext context, ContextHubRequestActor actor)
        => context.User.HasClaim(ContextHubAuthentication.DashboardServiceClaim, "true") &&
            actor.HasUser && actor.IsInteractiveUser && !actor.IsServiceActor &&
            actor.AuthenticationSessionId?.StartsWith("dashboard:", StringComparison.Ordinal) == true;

    private sealed record PersonalTotpStartBody(string? Password);
    private sealed record PersonalTotpConfirmBody(Guid FactorId, string? Code);
}
