using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Memory.McpServer;

internal static class DashboardInitialSecretVersionEndpoints
{
    public static void MapDashboardInitialSecretVersionEndpoints(this RouteGroupBuilder secrets, bool requireAuthentication)
    {
        var initial = secrets.MapGroup("/{secretId:guid}/dashboard/initial-version")
            .WithMetadata(new DashboardCookieSessionBinding(Required: true))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.SecretsManage);
        initial.MapPost("/authorize", AuthorizeAsync).WithMetadata(new RequestSizeLimitAttribute(16 * 1024));
        initial.MapPost(string.Empty, UploadAsync);
    }

    private static async Task<IResult> AuthorizeAsync(Guid secretId, DashboardInitialVersionAuthorizationBody request,
        HttpContext context, IRequestActorAccessor actors, ISecretManagementService secrets, IStepUpAuthenticationService stepUp)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAuthorizedDashboardActor(context, actors.Current)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var projectId = request.ProjectId?.Trim();
        if (secretId == Guid.Empty || !IsProjectId(projectId) || request.ExpectedRevision <= 0 ||
            request.Password is not { Length: > 0 and <= 1024 })
            return Results.BadRequest();

        var policy = StepUpRiskPolicy.Describe(StepUpOperationClass.SecretVersionCreate);
        if (policy.Outcome != StepUpRequirementOutcome.RequiresStepUp || policy.RequiredAssurance != AssuranceLevel.Aal1)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        try
        {
            await secrets.ValidateDashboardInitialVersionAsync(secretId, projectId!, request.ExpectedRevision, context.RequestAborted);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Conflict();
        }

        try
        {
            var assertion = await stepUp.CreatePasswordAssertionAsync(new(request.Password,
                SecretManagementService.DashboardInitialVersionPurpose(request.ExpectedRevision), "Secret", secretId.ToString("D"), MaxUses: 1),
                context.RequestAborted);
            return Results.Ok(assertion);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
    }

    private static async Task<IResult> UploadAsync(Guid secretId, HttpContext context, IRequestActorAccessor actors,
        ISecretManagementService secrets, IOptions<SecretManagementOptions> settings)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAuthorizedDashboardActor(context, actors.Current)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var request = context.Request;
        var projects = request.Query["projectId"];
        var projectId = projects.Count == 1 ? projects[0]?.Trim() : null;
        if (secretId == Guid.Empty || !IsProjectId(projectId) ||
            !string.Equals(request.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
            request.ContentLength is not > 0 || request.ContentLength > settings.Value.NormalizedMaxSecretBytes ||
            !TryReadRevision(request, "X-Expected-Secret-Revision", out var expectedRevision) ||
            ReadHeader(request, "X-Request-Id") is not { Length: > 0 and <= 200 } requestId || requestId.Contains('\0') ||
            !Guid.TryParseExact(ReadHeader(request, "X-Step-Up-Assertion-Id"), "D", out var assertionId) || assertionId == Guid.Empty ||
            ReadHeader(request, "X-Step-Up-Nonce") is not { Length: > 0 and <= 128 } nonce ||
            !TryReadRevision(request, "X-Step-Up-Revision", out var assertionRevision))
            return Results.BadRequest();

        var material = new byte[checked((int)request.ContentLength.Value)];
        try
        {
            await request.Body.ReadExactlyAsync(material, context.RequestAborted);
            if (await request.Body.ReadAsync(material.AsMemory(0, 1), context.RequestAborted) != 0) return Results.BadRequest();
            var proof = new StepUpProof(assertionId, nonce, assertionRevision);
            var result = await secrets.AddDashboardInitialVersionAsync(new(secretId, projectId!, material, expectedRevision, requestId, proof),
                context.RequestAborted);
            return Results.Ok(result);
        }
        catch (EndOfStreamException)
        {
            return Results.BadRequest();
        }
        catch (StepUpRequiredException exception)
        {
            return exception.Decision.ReasonCode == "StepUpAssertionInvalid" ? Results.Conflict() : Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Conflict();
        }
        catch (InvalidOperationException exception) when (exception.Message == "Secret mutation request was already used.")
        {
            return Results.Conflict();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            return Results.Conflict();
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure })
        {
            return Results.Conflict();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
        }
    }

    private static bool IsAuthorizedDashboardActor(HttpContext context, ContextHubRequestActor actor)
        => PersonalMfaEndpoints.IsDashboardCookieActor(context, actor) && actor.HasScope(SecurityScopes.SecretsManage);

    private static bool IsProjectId(string? value)
        => value is { Length: > 0 and <= 512 } && value != ProjectContext.AllProjectIdsSentinel && !value.Contains('\0');

    private static string? ReadHeader(HttpRequest request, string name)
        => request.Headers.TryGetValue(name, out var values) && values.Count == 1 ? values[0]?.Trim() : null;

    private static bool TryReadRevision(HttpRequest request, string header, out long value)
        => long.TryParse(ReadHeader(request, header), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record DashboardInitialVersionAuthorizationBody(string? ProjectId, long ExpectedRevision, string? Password);
}
