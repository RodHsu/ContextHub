using System.Text;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Memory.McpServer;

internal static class PersonalWebAuthnEndpoints
{
    private const string EnrollmentPurpose = "mfa:webauthn:register";
    private const string ResourceType = "User";
    private const int MaxPasswordLength = 1024;
    private const int MaxCredentialBytes = 64 * 1024;

    public static void MapPersonalWebAuthnEndpoints(this RouteGroupBuilder personal)
    {
        var webAuthn = personal.MapGroup("/webauthn");
        webAuthn.MapPost("/start", StartAsync).WithMetadata(new RequestSizeLimitAttribute(8 * 1024));
        webAuthn.MapPost("/start-with-totp", StartWithTotpAsync).WithMetadata(new RequestSizeLimitAttribute(1024));
        webAuthn.MapPost("/complete", CompleteAsync).WithMetadata(new RequestSizeLimitAttribute(MaxCredentialBytes + 1024));
    }

    private static async Task<IResult> StartAsync(PersonalWebAuthnStartBody request, HttpContext context,
        IRequestActorAccessor actors, IStepUpAuthenticationService stepUp, IMultiFactorAuthenticationService mfa)
    {
        context.Response.Headers.CacheControl = "no-store";
        var actor = actors.Current;
        if (!PersonalMfaEndpoints.IsDashboardCookieActor(context, actor)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (string.IsNullOrEmpty(request.Password) || request.Password.Length > MaxPasswordLength || !IsSupportedKind(request.Kind))
            return Results.BadRequest();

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

        return await StartRegistrationAsync(request.Kind, assertion, mfa, context.RequestAborted);
    }

    private static async Task<IResult> StartWithTotpAsync(PersonalWebAuthnStartWithTotpBody request, HttpContext context,
        IRequestActorAccessor actors, IMultiFactorAuthenticationService mfa)
    {
        context.Response.Headers.CacheControl = "no-store";
        var actor = actors.Current;
        if (!PersonalMfaEndpoints.IsDashboardCookieActor(context, actor)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request.Code is not { Length: 6 } || !request.Code.All(char.IsAsciiDigit) || !IsSupportedKind(request.Kind))
            return Results.BadRequest();

        try
        {
            var status = await mfa.ReadPersonalStatusAsync(context.RequestAborted);
            if (!status.HasActiveTotp || status.HasActiveWebAuthn)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        StepUpAssertionResult assertion;
        try
        {
            assertion = await mfa.VerifyTotpAsync(
                new(request.Code, EnrollmentPurpose, ResourceType, actor.UserId!.Value.ToString("D"), MaxUses: 1),
                context.RequestAborted);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }

        return await StartRegistrationAsync(request.Kind, assertion, mfa, context.RequestAborted);
    }

    private static async Task<IResult> StartRegistrationAsync(WebAuthnCredentialKind kind, StepUpAssertionResult assertion,
        IMultiFactorAuthenticationService mfa, CancellationToken cancellationToken)
    {
        try
        {
            var result = await mfa.StartWebAuthnRegistrationAsync(
                new(kind, new StepUpProof(assertion.AssertionId, assertion.Nonce, assertion.Revision)), cancellationToken);
            var expiresAt = assertion.ExpiresAt < result.ExpiresAt ? assertion.ExpiresAt : result.ExpiresAt;
            return Results.Ok(new
            {
                result.CeremonyId,
                Options = JsonSerializer.Deserialize<JsonElement>(result.OptionsJson),
                ExpiresAt = expiresAt
            });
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

    private static async Task<IResult> CompleteAsync(PersonalWebAuthnCompleteBody request, HttpContext context,
        IRequestActorAccessor actors, IMultiFactorAuthenticationService mfa)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!PersonalMfaEndpoints.IsDashboardCookieActor(context, actors.Current))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request.CeremonyId == Guid.Empty || request.Credential.ValueKind != JsonValueKind.Object)
            return Results.BadRequest();

        var credentialJson = request.Credential.GetRawText();
        if (Encoding.UTF8.GetByteCount(credentialJson) > MaxCredentialBytes) return Results.BadRequest();

        try
        {
            await mfa.CompleteWebAuthnRegistrationAsync(new(request.CeremonyId, credentialJson), context.RequestAborted);
            return Results.Ok(new { Registered = true });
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

    private static bool IsSupportedKind(WebAuthnCredentialKind kind)
        => kind is WebAuthnCredentialKind.Passkey or WebAuthnCredentialKind.RoamingSecurityKey;

    private sealed record PersonalWebAuthnStartBody(string? Password, WebAuthnCredentialKind Kind);
    private sealed record PersonalWebAuthnStartWithTotpBody(string? Code, WebAuthnCredentialKind Kind);
    private sealed record PersonalWebAuthnCompleteBody(Guid CeremonyId, JsonElement Credential);
}
