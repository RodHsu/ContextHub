using Memory.Application;

namespace Memory.McpServer;

internal static class ManagedTransferContentEndpoints
{
    public static RouteHandlerBuilder MapManagedTransferContentEndpoint(this RouteGroupBuilder transfers)
        => transfers.MapGet("/{sessionId:guid}/content", async (
            Guid sessionId, long offset, int length, HttpContext context, IManagedTransferService service,
            ILoggerFactory loggerFactory, CancellationToken cancellationToken) =>
        {
            context.Response.ContentType = "application/octet-stream";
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
            catch (ManagedObjectReadUnavailableException)
            {
                var responseStarted = context.Response.HasStarted;
                loggerFactory.CreateLogger("Memory.McpServer.ManagedTransferContent")
                    .LogWarning("Managed object storage read unavailable. ResponseStarted={ResponseStarted}", responseStarted);
                if (responseStarted)
                {
                    context.Abort();
                    return;
                }

                context.Response.ContentLength = null;
                context.Response.ContentType = null;
                await Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Managed object storage is unavailable for reading.",
                    extensions: new Dictionary<string, object?> { ["code"] = "StorageUnavailable" }).ExecuteAsync(context);
            }
        });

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
