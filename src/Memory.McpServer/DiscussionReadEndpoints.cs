using Memory.Application;

namespace Memory.McpServer;

public static class DiscussionReadEndpoints
{
    public static void MapDiscussionReads(this RouteGroupBuilder discussions)
    {
        discussions.MapGet("/threads", async (string? projectId, string? hostProjectId, string? status, int? limit, int? offset, bool? includeArchived, IProjectDiscussionService service, CancellationToken cancellationToken)
            => Results.Ok(await service.ListThreadsAsync(new DiscussionThreadListRequest(projectId, hostProjectId, status, limit ?? 50, includeArchived ?? false, offset ?? 0), cancellationToken)));
        discussions.MapGet("/threads/{threadId:guid}", async (Guid threadId, string? readerProjectId, IProjectDiscussionService service,
            CancellationToken cancellationToken, int? limit, Guid? beforeMessageId, Guid? afterMessageId, Guid? messageId) =>
        {
            try
            {
                var result = limit is null && beforeMessageId is null && afterMessageId is null && messageId is null
                    ? await service.GetThreadAsync(threadId, readerProjectId, cancellationToken)
                    : await service.GetPageAsync(threadId, readerProjectId, new(limit ?? 40, beforeMessageId, afterMessageId, messageId), cancellationToken);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (ArgumentException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["discussion"] = [ex.Message] });
            }
        });
    }
}
