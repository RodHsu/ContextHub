using Memory.Application;

namespace Memory.McpServer;

public static class SkillCanonicalTagBindingEndpoints
{
    public static void MapSkillCanonicalTagBindings(this RouteGroupBuilder skills, bool requireAuthentication)
    {
        var group = skills.MapGroup("/{skillId:guid}/canonical-tags");
        group.RequireScopeIfEnabled(requireAuthentication, SecurityScopes.SkillsManage);
        group.MapGet("/restorable", ListRestorableAsync);
        group.MapPost("/binding-operations", ApplyAsync);
    }

    private static async Task<IResult> ListRestorableAsync(Guid skillId, string? projectId, int? offset, int? limit,
        ISkillCanonicalTagBindingService service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await service.ListRestorableAsync(skillId, projectId, offset ?? 0, limit ?? 25, context.RequestAborted));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidBindingQuery" });
        }
    }

    private static async Task<IResult> ApplyAsync(Guid skillId, SkillCanonicalTagBindingRequest request,
        ISkillCanonicalTagBindingService service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (skillId != request.SkillId)
            return Results.BadRequest(new { code = "TargetMismatch" });

        try
        {
            return Results.Ok(await service.ApplyAsync(request, context.RequestAborted));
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
            return Results.BadRequest(new { code = "InvalidBindingOperation" });
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("SkillCanonicalTagBinding")
                .LogWarning("The original Skill tag binding operation could not be confirmed. Trace {TraceId}", context.TraceIdentifier);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The original Skill tag binding operation could not be confirmed.",
                extensions: new Dictionary<string, object?> { ["code"] = "RequestOutcomeUnknown" });
        }
    }
}
