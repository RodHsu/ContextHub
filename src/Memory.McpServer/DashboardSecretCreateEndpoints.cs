using System.Text.Json.Serialization;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Memory.McpServer;

internal static class DashboardSecretCreateEndpoints
{
    private const string CreatePurpose = "secret:create";
    private const string ProjectResourceType = "Project";
    private const int MaxProjectIdLength = 512;
    private const int MaxNameLength = 300;
    private const int MaxPasswordLength = 1024;

    public static void MapDashboardSecretCreateEndpoint(this RouteGroupBuilder secrets, bool requireAuthentication)
        => secrets.MapPost("/dashboard/create", CreateAsync)
            .WithMetadata(new DashboardCookieSessionBinding(Required: true), new RequestSizeLimitAttribute(16 * 1024))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.SecretsManage);

    private static async Task<IResult> CreateAsync(DashboardSecretCreateBody request, HttpContext context,
        IRequestActorAccessor actors, IPlatformFoundationStore foundation, IStepUpAuthenticationService stepUp,
        ISecretManagementService secrets)
    {
        context.Response.Headers.CacheControl = "no-store";
        var actor = actors.Current;
        if (!PersonalMfaEndpoints.IsDashboardCookieActor(context, actor) || !actor.HasScope(SecurityScopes.SecretsManage))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var projectId = request.ProjectId?.Trim();
        var name = request.Name?.Trim();
        if (projectId is not { Length: > 0 and <= MaxProjectIdLength } || projectId == ProjectContext.AllProjectIdsSentinel ||
            projectId.Contains('\0') || name is not { Length: > 0 and <= MaxNameLength } || name.Contains('\0') ||
            request.Kind is not { } kind || !Enum.IsDefined(kind) ||
            request.Password is not { Length: > 0 and <= MaxPasswordLength })
            return Results.BadRequest();

        var policy = StepUpRiskPolicy.Describe(StepUpOperationClass.SecretCreate);
        if (policy.Outcome != StepUpRequirementOutcome.RequiresStepUp || policy.RequiredAssurance != AssuranceLevel.Aal1)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        try
        {
            ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: true);
            var rights = await foundation.EvaluateAsync(projectId, actor.UserId!.Value.ToString("D"), ["secret.manage"],
                null, null, context.RequestAborted);
            if (!rights.Decisions.Single().Allowed) return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        StepUpAssertionResult assertion;
        try
        {
            assertion = await stepUp.CreatePasswordAssertionAsync(
                new(request.Password, CreatePurpose, ProjectResourceType, projectId, MaxUses: 1), context.RequestAborted);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }

        try
        {
            var proof = new StepUpProof(assertion.AssertionId, assertion.Nonce, assertion.Revision);
            return Results.Ok(await secrets.CreateAsync(new(projectId, name, kind, proof), context.RequestAborted));
        }
        catch (StepUpRequiredException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (InvalidOperationException exception) when (exception.Message == "An active secret with the same name already exists.")
        {
            return Results.Conflict();
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ix_secrets_scope_name" or "pi1_ix_secrets_scope_name" })
        {
            return Results.Conflict();
        }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record DashboardSecretCreateBody(string? ProjectId, string? Name, SecretKind? Kind, string? Password);
}
