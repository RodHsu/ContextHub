using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memory.Application;
using Microsoft.AspNetCore.Mvc;

namespace Memory.McpServer;

internal static class PersonalRecoveryCodeEndpoints
{
    private const int MaxCredentialBytes = 64 * 1024;

    public static void MapPersonalRecoveryCodeEndpoints(this RouteGroupBuilder personal)
    {
        var recoveryCodes = personal.MapGroup("/recovery-codes");
        recoveryCodes.MapPost("/start", StartAsync).WithMetadata(new RequestSizeLimitAttribute(1024));
        recoveryCodes.MapPost("/complete", CompleteAsync).WithMetadata(new RequestSizeLimitAttribute(MaxCredentialBytes + 1024));
    }

    private static async Task<IResult> StartAsync(JsonElement request, HttpContext context,
        IRequestActorAccessor actors, IMultiFactorAuthenticationService mfa)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!PersonalMfaEndpoints.IsDashboardCookieActor(context, actors.Current))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject().Any()) return Results.BadRequest();

        try
        {
            var result = await mfa.StartPersonalRecoveryCodeRegenerationAsync(context.RequestAborted);
            return Results.Ok(new
            {
                result.CeremonyId,
                Options = JsonSerializer.Deserialize<JsonElement>(result.OptionsJson),
                result.ExpiresAt
            });
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    private static async Task<IResult> CompleteAsync(PersonalRecoveryCodeCompleteBody request, HttpContext context,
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
            var result = await mfa.CompletePersonalRecoveryCodeRegenerationAsync(request.CeremonyId, credentialJson, context.RequestAborted);
            return Results.Ok(new { result.RecoveryCodes });
        }
        catch (MfaAuthorityStaleException)
        {
            return Results.Conflict();
        }
        catch (StepUpRequiredException)
        {
            return Results.Conflict();
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record PersonalRecoveryCodeCompleteBody(Guid CeremonyId, JsonElement Credential);
}
