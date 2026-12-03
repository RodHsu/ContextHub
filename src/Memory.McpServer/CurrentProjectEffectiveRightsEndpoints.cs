using System.Data.Common;
using Memory.Application;

namespace Memory.McpServer;

public static class CurrentProjectEffectiveRightsEndpoints
{
    public static RouteGroupBuilder MapCurrentProjectEffectiveRightsEndpoint(this RouteGroupBuilder hierarchy, bool requireAuthentication)
    {
        hierarchy.MapGet("/effective-rights/current", ReadAsync)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        return hierarchy;
    }

    private static async Task<IResult> ReadAsync(HttpContext context, IPlatformFoundationStore foundation, IRequestActorAccessor actorAccessor)
    {
        context.Response.Headers.CacheControl = "no-store";
        var actor = actorAccessor.Current;
        if (!actor.IsAuthenticated || actor.IsServiceActor || actor.TenantId is not Guid tenantId || tenantId == Guid.Empty ||
            actor.UserId is not Guid userId || userId == Guid.Empty)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var query = context.Request.Query;
        var project = query["projectId"].ToString().Trim();
        if (query.Count != 2 || query["projectId"].Count != 1 || query["rights"].Count != 1 ||
            project.Length is 0 or > 200 || project.Any(char.IsControl) ||
            project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal) ||
            ProjectContext.Matches(project, ProjectContext.DefaultProjectId) || ProjectContext.IsShared(project) || ProjectContext.IsUser(project))
            return Invalid();

        var rights = query["rights"].ToString().Split(',', 9, StringSplitOptions.TrimEntries);
        var requestedRights = rights.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (rights.Length is 0 or > 8 || requestedRights.Count != rights.Length ||
            rights.Any(right => right.Length is 0 or > 200 || right == "*" || right.Any(char.IsControl)))
            return Invalid();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            ActorAuthorization.EnsureProjectAllowed(actor, project, write: false);
            var result = await foundation.EvaluateAsync(project, userId.ToString("D"), rights, null, null, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (!ProjectContext.Matches(project, result.ProjectId) ||
                !Guid.TryParseExact(result.PrincipalId, "D", out var resultPrincipal) || resultPrincipal != userId ||
                result.Decisions.Count != rights.Length || !requestedRights.SetEquals(result.Decisions.Select(decision => decision.Right)))
                return Unavailable();

            return Results.Ok(result);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.NotFound();
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return Unavailable();
        }
        catch (Exception exception) when (exception is DbException or TimeoutException or InvalidOperationException)
        {
            return Unavailable();
        }
    }

    private static IResult Invalid() => Results.BadRequest(new { code = "InvalidCurrentEffectiveRights" });

    private static IResult Unavailable() => Results.Problem(
        title: "Current project effective rights are unavailable.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        extensions: new Dictionary<string, object?> { ["code"] = "CurrentEffectiveRightsUnavailable" });
}
