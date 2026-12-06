using Memory.Application;

namespace Memory.McpServer;

public static class ManagedFileReadEndpoints
{
    public static RouteGroupBuilder MapFileMetadataReadEndpoints(this RouteGroupBuilder files, bool requireAuthentication)
    {
        files.MapGet("/dlp-summary", (string? projectId, HttpContext context, IManagedFileReadService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ReadAsync(async () =>
            {
                try { return Results.Ok(await service.GetDlpSummaryAsync(projectId, ct)); }
                catch (ArgumentException ex) when (ex.ParamName == nameof(projectId)) { return Results.BadRequest(); }
            }, ct);
        }).RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        files.MapGet("/inventory", (string projectId, int? limit, int? offset, IManagedFileReadService service, CancellationToken ct)
            => ReadProjectAsync(projectId, async () => Results.Ok(await service.ListAsync(projectId, limit ?? 50, offset ?? 0, ct)), ct))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        files.MapPost("/inventory/search", (ManagedFileNameSearchRequest request, HttpContext context, IManagedFileReadService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ReadAsync(async () =>
            {
                try { return Results.Ok(await service.SearchByNameAsync(request, ct)); }
                catch (ArgumentException) { return Results.BadRequest(); }
                catch (UnauthorizedAccessException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
            }, ct);
        }).RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        files.MapGet("/{fileId:guid}", (string projectId, Guid fileId, IManagedFileReadService service, CancellationToken ct)
            => ReadProjectAsync(projectId, async () => await service.GetAsync(projectId, fileId, ct) is { } result ? Results.Ok(result) : Results.NotFound(), ct))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        files.MapGet("/{fileId:guid}/versions", (string projectId, Guid fileId, int? limit, int? offset, IManagedFileReadService service, CancellationToken ct)
            => ReadProjectAsync(projectId, async () => await service.ListVersionsAsync(projectId, fileId, limit ?? 50, offset ?? 0, ct) is { } result ? Results.Ok(result) : Results.NotFound(), ct))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        files.MapGet("/{fileId:guid}/versions/{versionId:guid}", (string projectId, Guid fileId, Guid versionId, IManagedFileReadService service, CancellationToken ct)
            => ReadProjectAsync(projectId, async () => await service.GetVersionAsync(projectId, fileId, versionId, ct) is { } result ? Results.Ok(result) : Results.NotFound(), ct))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        files.MapGet("/{fileId:guid}/parents", (string? projectId, Guid fileId, int? limit, int? offset,
            HttpContext context, IManagedFileReadService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ReadAsync(async () =>
            {
                try
                {
                    return await service.ListParentsAsync(projectId, fileId, limit ?? 25, offset ?? 0, ct) is { } page
                        ? Results.Ok(page) : Results.NotFound();
                }
                catch (ArgumentException ex) when (ex.ParamName == nameof(projectId)) { return Results.BadRequest(); }
                catch (UnauthorizedAccessException) { return Results.NotFound(); }
            }, ct);
        }).RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        files.MapGet("/{fileId:guid}/versions/{versionId:guid}/quarantine-review", (string? projectId, Guid fileId, Guid versionId,
            HttpContext context, IManagedFileReadService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ReadAsync(async () =>
            {
                try
                {
                    return await service.GetQuarantineReviewAsync(projectId, fileId, versionId, ct) is { } result
                        ? Results.Ok(result) : Results.NotFound();
                }
                catch (ArgumentException ex) when (ex.ParamName == nameof(projectId)) { return Results.BadRequest(); }
            }, ct);
        }).RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.SecurityManage);
        files.MapGet("/{fileId:guid}/versions/{versionId:guid}/security-findings", (string? projectId, Guid fileId, Guid versionId,
            long? classificationRevision, int? limit, int? offset, HttpContext context, IManagedFileReadService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ReadAsync(async () =>
            {
                try
                {
                    return await service.GetSecurityFindingsAsync(projectId, fileId, versionId, classificationRevision, limit ?? 25, offset ?? 0, ct)
                        is { } page ? Results.Ok(page) : Results.NotFound();
                }
                catch (ArgumentException) { return Results.BadRequest(); }
                catch (UnauthorizedAccessException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
            }, ct);
        }).RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.SecurityManage);
        files.MapGet("/{fileId:guid}/canonical-tags", (string? projectId, Guid fileId, int? limit, int? offset,
            HttpContext context, IManagedFileReadService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ReadAsync(async () =>
            {
                try
                {
                    return await service.ListCanonicalTagsAsync(projectId, fileId, limit ?? 50, offset ?? 0, ct) is { } page
                        ? Results.Ok(page) : Results.NotFound();
                }
                catch (ArgumentException) { return Results.BadRequest(); }
                catch (UnauthorizedAccessException) { return Results.NotFound(); }
            }, ct);
        }).RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        return files;
    }

    private static Task<IResult> ReadProjectAsync(string projectId, Func<Task<IResult>> read, CancellationToken caller)
        => string.IsNullOrWhiteSpace(projectId) ? Task.FromResult(Results.BadRequest()) : ReadAsync(read, caller);

    private static async Task<IResult> ReadAsync(Func<Task<IResult>> read, CancellationToken caller)
    {
        try { return await read(); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "File metadata read did not complete.", extensions: new Dictionary<string, object?> { ["code"] = "MetadataReadIncomplete" });
        }
    }
}
