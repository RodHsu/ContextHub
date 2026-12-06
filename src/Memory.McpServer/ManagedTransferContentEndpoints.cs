using Memory.Application;

namespace Memory.McpServer;

internal static class ManagedTransferContentEndpoints
{
    public static RouteHandlerBuilder MapManagedUploadStatusEndpoint(this RouteGroupBuilder transfers)
        => transfers.MapGet("/{sessionId:guid}/status", async (
            Guid sessionId, int? afterChunkIndex, int? limit, long? expectedRevision, HttpContext context,
            IManagedTransferService service, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                var capability = context.Request.Headers["X-ContextHub-Capability"];
                if (capability.Count != 1 || string.IsNullOrWhiteSpace(capability[0]))
                    return Results.NotFound();

                var request = new ManagedUploadStatusRequest(sessionId, capability[0]!.Trim(), afterChunkIndex,
                    limit ?? 64, expectedRevision);
                return Results.Ok(await service.GetUploadStatusAsync(request, cancellationToken));
            }
            catch (UnauthorizedAccessException)
            {
                return Results.NotFound();
            }
            catch (ArgumentException)
            {
                return Results.BadRequest();
            }
            catch (ManagedUploadStatusRevisionChangedException ex)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: ex.Message,
                    extensions: new Dictionary<string, object?> { ["code"] = "UploadStatusRevisionChanged" });
            }
        });

    public static RouteHandlerBuilder MapManagedUploadCancellationEndpoint(this RouteGroupBuilder transfers)
        => transfers.MapPost("/{sessionId:guid}/cancel", async (
            Guid sessionId, HttpContext context, IManagedTransferService service, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var capability = context.Request.Headers["X-ContextHub-Capability"];
            if (capability.Count != 1 || string.IsNullOrWhiteSpace(capability[0]))
                return Results.NotFound();

            try
            {
                await service.CancelUploadAsync(sessionId, capability[0]!.Trim(), cancellationToken);
                return Results.NoContent();
            }
            catch (UnauthorizedAccessException)
            {
                return Results.NotFound();
            }
            catch (ManagedUploadAlreadyCompletedException ex)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: ex.Message,
                    extensions: new Dictionary<string, object?> { ["code"] = "UploadAlreadyCompleted" });
            }
        });

    public static RouteHandlerBuilder MapManagedTransferCompletionEndpoint(this RouteGroupBuilder transfers)
        => transfers.MapPost("/{sessionId:guid}/complete", async (
            Guid sessionId, HttpRequest request, IManagedTransferService service, CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await service.CompleteUploadAsync(
                    sessionId,
                    RequireTransferHeader(request, "X-ContextHub-Capability"),
                    RequireTransferRevision(request),
                    RequireTransferHeader(request, "X-Request-Id"),
                    cancellationToken));
            }
            catch (ManagedObjectReadUnavailableException)
            {
                request.HttpContext.Response.Headers.CacheControl = "no-store";
                return StorageUnavailableProblem();
            }
            catch (ManagedObjectContentMissingException)
            {
                request.HttpContext.Response.Headers.CacheControl = "no-store";
                return ContentMissingProblem("Managed upload content is unavailable.");
            }
            catch (ManagedObjectContentIntegrityException)
            {
                request.HttpContext.Response.Headers.CacheControl = "no-store";
                return IntegrityFailureProblem();
            }
        });

    public static RouteHandlerBuilder MapManagedTransferContentEndpoint(this RouteGroupBuilder transfers)
        => transfers.MapGet("/{sessionId:guid}/content", async (
            Guid sessionId, long offset, int length, HttpContext context, IManagedTransferService service,
            ILoggerFactory loggerFactory, CancellationToken cancellationToken) =>
        {
            context.Response.ContentType = "application/octet-stream";
            if (length > 0)
                context.Response.ContentLength = length;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            try
            {
                await service.CopyRangeAsync(new ManagedRangeReadRequest(
                    sessionId,
                    RequireTransferHeader(context.Request, "X-ContextHub-Capability"),
                    RequireTransferRevision(context.Request),
                    RequireTransferHeader(context.Request, "X-Request-Id"),
                    offset,
                    length), context.Response.Body, cancellationToken);
            }
            catch (ManagedRangeOutsideBoundaryException)
            {
                await WriteContentProblemAsync(context, Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Requested managed file range is invalid.",
                    extensions: new Dictionary<string, object?> { ["code"] = "InvalidRange" }));
            }
            catch (ManagedObjectReadUnavailableException)
            {
                var responseStarted = context.Response.HasStarted;
                loggerFactory.CreateLogger("Memory.McpServer.ManagedTransferContent")
                    .LogWarning("Managed object storage read unavailable. ResponseStarted={ResponseStarted}", responseStarted);
                await WriteContentProblemAsync(context, StorageUnavailableProblem());
            }
            catch (ManagedObjectContentMissingException)
            {
                loggerFactory.CreateLogger("Memory.McpServer.ManagedTransferContent")
                    .LogWarning("Managed object content is missing. ResponseStarted={ResponseStarted}", context.Response.HasStarted);
                await WriteContentProblemAsync(context, ContentMissingProblem("Managed object content is unavailable."));
            }
            catch (ManagedObjectContentIntegrityException)
            {
                loggerFactory.CreateLogger("Memory.McpServer.ManagedTransferContent")
                    .LogWarning("Managed object integrity validation failed. ResponseStarted={ResponseStarted}", context.Response.HasStarted);
                await WriteContentProblemAsync(context, IntegrityFailureProblem());
            }
        });

    private static Task WriteContentProblemAsync(HttpContext context, IResult problem)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return Task.CompletedTask;
        }

        context.Response.ContentLength = null;
        context.Response.ContentType = null;
        return problem.ExecuteAsync(context);
    }

    private static IResult StorageUnavailableProblem()
        => Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Managed object storage is unavailable for reading.",
            extensions: new Dictionary<string, object?> { ["code"] = "StorageUnavailable" });

    private static IResult IntegrityFailureProblem()
        => Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Managed object content failed integrity validation.",
            extensions: new Dictionary<string, object?> { ["code"] = "IntegrityFailure" });

    private static IResult ContentMissingProblem(string title)
        => Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: title,
            extensions: new Dictionary<string, object?> { ["code"] = "ContentMissing" });

    internal static string RequireTransferHeader(HttpRequest request, string name)
    {
        var value = request.Headers[name].ToString().Trim();
        if (string.IsNullOrWhiteSpace(value)) throw new BadHttpRequestException($"{name} is required.");
        return value;
    }

    internal static long RequireTransferRevision(HttpRequest request)
    {
        var value = RequireTransferHeader(request, "X-Transfer-Revision");
        return long.TryParse(value, out var revision) && revision > 0
            ? revision
            : throw new BadHttpRequestException("X-Transfer-Revision must be a positive integer.");
    }
}
