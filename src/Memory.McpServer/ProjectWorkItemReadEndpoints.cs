using Memory.Application;
using Memory.Domain;

namespace Memory.McpServer;

public static class ProjectWorkItemReadEndpoints
{
    public static RouteGroupBuilder MapWorkItemReadEndpoints(this RouteGroupBuilder workItems, bool requireAuthentication)
    {
        workItems.MapGet(string.Empty, async (string projectId, string? status, string? excludeStatus, string? definitionState, int? limit, int? offset,
            bool? includeArchived, string? query, IProjectWorkItemService service, CancellationToken cancellationToken) =>
        {
            if (!EnumParser.TryParse(status, out ProjectWorkItemStatus? parsedStatus, out var error))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = [error ?? "Unsupported ProjectWorkItemStatus value."] });
            }
            if (!EnumParser.TryParse(excludeStatus, out ProjectWorkItemStatus? parsedExcludedStatus, out var excludeError) ||
                parsedExcludedStatus is { } excluded && !Enum.IsDefined(excluded))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["excludeStatus"] = [excludeError ?? "Unsupported ProjectWorkItemStatus value."] });
            }
            if (!EnumParser.TryParse(definitionState, out ProjectWorkItemDefinitionState? parsedDefinitionState, out var definitionError))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["definitionState"] = [definitionError ?? "Unsupported ProjectWorkItemDefinitionState value."] });
            }
            var term = query?.Trim();
            if (term?.Length > ProjectWorkItemListRequest.MaxQueryLength)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["query"] = [$"Search text must not exceed {ProjectWorkItemListRequest.MaxQueryLength} characters."]
                });
            }
            return Results.Ok(await service.ListAsync(new ProjectWorkItemListRequest(ProjectContext.Normalize(projectId), parsedStatus,
                limit ?? 100, includeArchived ?? false, Offset: offset ?? 0, DefinitionState: parsedDefinitionState)
            { Query = string.IsNullOrEmpty(term) ? null : term, ExcludeStatus = parsedExcludedStatus }, cancellationToken));
        }).RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        workItems.MapGet("/{id:guid}", async (Guid id, bool? includeArchived, string? projectId, IProjectWorkItemService service,
            HttpResponse response, CancellationToken cancellationToken) =>
        {
            response.Headers.CacheControl = "no-store";
            try
            {
                var item = projectId is null
                    ? await service.GetAsync(id, includeArchived ?? false, cancellationToken)
                    : await service.GetInProjectAsync(projectId, id, includeArchived ?? false, cancellationToken);
                return item is not null ? (IResult)Results.Ok(item) : Results.NotFound();
            }
            catch (UnauthorizedAccessException)
            {
                // Read-scope authentication is enforced by the endpoint filter first.
                // Never expose a private resource's actual project through a service error.
                return Results.NotFound();
            }
        })
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead);
        return workItems;
    }
}
