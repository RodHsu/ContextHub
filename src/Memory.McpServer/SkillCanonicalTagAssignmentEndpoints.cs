using Memory.Application;

namespace Memory.McpServer;

public static class SkillCanonicalTagAssignmentEndpoints
{
    public static void MapSkillCanonicalTagAssignment(this RouteGroupBuilder skills, bool requireAuthentication)
    {
        skills.MapGet("/{skillId:guid}/canonical-tags/candidates",
                (Guid skillId, string? projectId, string? search, int? offset, int? limit,
                    ISkillCanonicalTagAssignmentService service, HttpContext context)
                    => ListCandidatesAsync(skillId, projectId, search, offset ?? 0, limit ?? 25, service, context))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.SkillsManage);
        skills.MapPost("/{skillId:guid}/canonical-tags",
                (Guid skillId, SkillCanonicalTagAssignmentRequest request, ISkillCanonicalTagAssignmentService service, HttpContext context)
                    => AssignAsync(skillId, request, service, context))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.SkillsManage);
    }

    private static async Task<IResult> ListCandidatesAsync(Guid skillId, string? projectId, string? search, int offset, int limit,
        ISkillCanonicalTagAssignmentService service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await service.ListCandidatesAsync(skillId, projectId, search, offset, limit, context.RequestAborted));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidCandidateQuery" });
        }
    }

    private static async Task<IResult> AssignAsync(Guid skillId, SkillCanonicalTagAssignmentRequest request,
        ISkillCanonicalTagAssignmentService service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (skillId == Guid.Empty || skillId != request.SkillId)
            return Results.BadRequest(new { code = "TargetMismatch" });

        try
        {
            return Results.Ok(await service.AssignAsync(request, context.RequestAborted));
        }
        catch (SkillCanonicalTagAssignmentConflictException error)
        {
            return Results.Conflict(new { code = error.Code, definitionRevision = error.DefinitionRevision });
        }
        catch (Exception error) when (error is UnauthorizedAccessException or KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidAssignment" });
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("SkillCanonicalTagAssignment")
                .LogWarning("The original Skill tag assignment outcome could not be confirmed. Trace {TraceId}", context.TraceIdentifier);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The original Skill tag assignment outcome could not be confirmed.",
                extensions: new Dictionary<string, object?> { ["code"] = "RequestOutcomeUnknown" });
        }
    }
}
