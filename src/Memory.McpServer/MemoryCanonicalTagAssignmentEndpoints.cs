using Memory.Application;

namespace Memory.McpServer;

internal static class MemoryCanonicalTagAssignmentEndpoints
{
    public static void MapProjectCanonicalTags(this RouteGroupBuilder projectInformation, bool requireAuthentication)
    {
        const MemoryCanonicalTagTargetKind kind = MemoryCanonicalTagTargetKind.Project;
        var tags = projectInformation.MapGroup("/{projectId}/canonical-tags");
        tags.RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);

        tags.MapGet("", (string projectId, int? offset, int? limit, IMemoryCanonicalTagAssignmentService service, HttpContext context)
            => ReadAsync(ct => service.ListAsync(kind, ProjectWorkspaceRouteId.Read(context, projectId, trailingSegments: 1),
                null, offset ?? 0, limit ?? 25, ct), context));
        tags.MapGet("/candidates", (string projectId, string? search, int? offset, int? limit, IMemoryCanonicalTagAssignmentService service, HttpContext context)
            => ReadAsync(ct => service.ListCandidatesAsync(kind, ProjectWorkspaceRouteId.Read(context, projectId, trailingSegments: 2),
                null, search, offset ?? 0, limit ?? 25, ct), context))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        tags.MapPost("", (string projectId, MemoryCanonicalTagAssignmentRequest request, IMemoryCanonicalTagAssignmentService service, HttpContext context)
            => AssignAsync(kind, ProjectWorkspaceRouteId.Read(context, projectId, trailingSegments: 1), null, request, service, context))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
    }

    public static void MapKnowledgeCanonicalTags(this RouteGroupBuilder memories, bool requireAuthentication)
    {
        const MemoryCanonicalTagTargetKind kind = MemoryCanonicalTagTargetKind.Knowledge;
        var tags = memories.MapGroup("/{memoryId:guid}/canonical-tags");

        tags.MapGet("", (Guid memoryId, string? projectId, int? offset, int? limit, IMemoryCanonicalTagAssignmentService service, HttpContext context)
            => ReadAsync(ct => service.ListAsync(kind, projectId, memoryId, offset ?? 0, limit ?? 25, ct), context));
        tags.MapGet("/candidates", (Guid memoryId, string? projectId, string? search, int? offset, int? limit, IMemoryCanonicalTagAssignmentService service, HttpContext context)
            => ReadAsync(ct => service.ListCandidatesAsync(kind, projectId, memoryId, search, offset ?? 0, limit ?? 25, ct), context))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        tags.MapPost("", (Guid memoryId, MemoryCanonicalTagAssignmentRequest request, IMemoryCanonicalTagAssignmentService service, HttpContext context)
            => AssignAsync(kind, null, memoryId, request, service, context))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
    }

    private static async Task<IResult> ReadAsync<T>(Func<CancellationToken, Task<T>> read, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await read(context.RequestAborted));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidTagQuery" });
        }
    }

    private static async Task<IResult> AssignAsync(MemoryCanonicalTagTargetKind kind, string? routeProjectId, Guid? routeTargetId,
        MemoryCanonicalTagAssignmentRequest request, IMemoryCanonicalTagAssignmentService service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (request.TargetId == Guid.Empty || (routeTargetId.HasValue && routeTargetId != request.TargetId) ||
            (routeProjectId is not null && (string.IsNullOrWhiteSpace(request.ProjectId) ||
                !ProjectContext.Matches(routeProjectId, request.ProjectId))))
            return Results.BadRequest(new { code = "TargetMismatch" });

        try
        {
            return Results.Ok(await service.AssignAsync(kind, request, context.RequestAborted));
        }
        catch (MemoryCanonicalTagAssignmentConflictException error)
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
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("MemoryCanonicalTagAssignment")
                .LogWarning("The original memory tag assignment outcome could not be confirmed. Trace {TraceId}", context.TraceIdentifier);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The original tag assignment outcome could not be confirmed.",
                extensions: new Dictionary<string, object?> { ["code"] = "RequestOutcomeUnknown" });
        }
    }
}
