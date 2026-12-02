using Memory.Application;

namespace Memory.McpServer;

public static class ManagedFileCanonicalTagAssignmentEndpoints
{
    public static void MapFileCanonicalTagAssignmentEndpoints(this RouteGroupBuilder files, bool requireAuthentication)
    {
        files.MapGet("/{fileId:guid}/canonical-tags/candidates",
                (Guid fileId, string? projectId, string? search, int? offset, int? limit,
                    IManagedFileCanonicalTagAssignmentService service, HttpContext context)
                    => ListCandidatesAsync(fileId, projectId, search, offset ?? 0, limit ?? 25, service, context))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        files.MapPost("/{fileId:guid}/canonical-tags",
                (Guid fileId, ManagedFileCanonicalTagAssignmentRequest request,
                    IManagedFileCanonicalTagAssignmentService service, HttpContext context)
                    => AssignAsync(fileId, request, service, context))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
    }

    private static async Task<IResult> ListCandidatesAsync(Guid fileId, string? projectId, string? search, int offset, int limit,
        IManagedFileCanonicalTagAssignmentService service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await service.ListCandidatesAsync(fileId, projectId, search, offset, limit, context.RequestAborted));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidCandidateQuery" });
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ReportUnavailable(context, "File tag candidates could not be read.", "CandidateReadIncomplete");
        }
    }

    private static async Task<IResult> AssignAsync(Guid fileId, ManagedFileCanonicalTagAssignmentRequest request,
        IManagedFileCanonicalTagAssignmentService service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (fileId == Guid.Empty || fileId != request.FileId)
            return Results.BadRequest(new { code = "TargetMismatch" });

        try
        {
            return Results.Ok(await service.AssignAsync(request, context.RequestAborted));
        }
        catch (ManagedFileCanonicalTagAssignmentConflictException error)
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
            return ReportUnavailable(context, "The original File tag assignment outcome could not be confirmed.", "RequestOutcomeUnknown");
        }
    }

    private static IResult ReportUnavailable(HttpContext context, string title, string code)
    {
        context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("ManagedFileCanonicalTagAssignment")
            .LogWarning("File tag operation did not complete. Code {Code}. Trace {TraceId}", code, context.TraceIdentifier);
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: title,
            extensions: new Dictionary<string, object?> { ["code"] = code });
    }
}
