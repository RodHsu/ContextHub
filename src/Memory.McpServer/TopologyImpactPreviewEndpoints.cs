using System.Data.Common;
using Memory.Application;
using Microsoft.EntityFrameworkCore;

namespace Memory.McpServer;

public static class TopologyImpactPreviewEndpoints
{
    public static RouteGroupBuilder MapTopologyImpactPreviewEndpoints(this RouteGroupBuilder hierarchy, bool requireAuthentication)
    {
        hierarchy.MapGet("/impact-preview/edges", ListPreviewEdgesAsync)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        hierarchy.MapGet("/impact-preview/edge", ReadEdgeRevisionAsync)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        hierarchy.MapPost("/impact-preview", PreviewAsync)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        hierarchy.MapPost("/impact-preview/coverage", PreviewCoverageAsync)
            .WithMetadata(new DashboardCookieSessionBinding(Required: false))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        hierarchy.MapPost("/impact-preview/apply", ApplyCoverageAsync)
            .WithMetadata(new DashboardCookieSessionBinding(Required: true))
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryRead)
            .RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        return hierarchy;
    }

    private static async Task<IResult> ListPreviewEdgesAsync(
        string? childProjectId, int? limit, int? offset, IPlatformFoundationStore service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var query = context.Request.Query;
        if (query[nameof(childProjectId)].Count != 1 || query[nameof(limit)].Count > 1 || query[nameof(offset)].Count > 1)
            return Results.BadRequest(new { code = "InvalidTopologyEdgeScope" });

        try
        {
            return Results.Ok(await service.ListTopologyPreviewEdgesAsync(new(childProjectId ?? "", limit ?? 25, offset ?? 0),
                context.RequestAborted));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidTopologyEdgeScope" });
        }
        catch (TopologyImpactPreviewUnavailableException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> ReadEdgeRevisionAsync(
        string? parentProjectId, string? childProjectId, string? dimension,
        IPlatformFoundationStore service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var query = context.Request.Query;
        if (query[nameof(parentProjectId)].Count != 1 || query[nameof(childProjectId)].Count != 1 ||
            query[nameof(dimension)].Count != 1)
        {
            return Results.BadRequest(new { code = "InvalidTopologyEdgeScope" });
        }

        try
        {
            var edge = await service.ReadTopologyEdgeRevisionAsync(
                new(parentProjectId ?? "", childProjectId ?? "", dimension ?? ""), context.RequestAborted);
            return edge is null ? Results.NotFound() : Results.Ok(edge);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidTopologyEdgeScope" });
        }
        catch (TopologyImpactPreviewUnavailableException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> PreviewAsync(
        TopologyImpactPreviewRequest request,
        IPlatformFoundationStore service,
        HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var preview = await service.PreviewDisablingEdgeAsync(request, context.RequestAborted);
            return preview is null ? Results.NotFound() : Results.Ok(preview);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidTopologyPreview" });
        }
        catch (SafeEditConflictException error) when (error.Code == SafeEditConflictCodes.StaleReadVersion)
        {
            return Results.Conflict(new { code = error.Code });
        }
        catch (TopologyImpactPreviewUnavailableException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> PreviewCoverageAsync(
        TopologyImpactCoverageRequest request, IPlatformFoundationStore service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await service.PreviewTopologyImpactCoverageAsync(request, context.RequestAborted);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidTopologyImpactCoverage" });
        }
        catch (SafeEditConflictException error) when (error.Code == SafeEditConflictCodes.StaleReadVersion)
        {
            return Results.Conflict(new { code = error.Code });
        }
        catch (Exception exception) when (exception is TopologyImpactPreviewUnavailableException or DbException or TimeoutException or InvalidOperationException)
        {
            return Results.Problem(
                title: "Topology impact coverage is unavailable.",
                statusCode: StatusCodes.Status503ServiceUnavailable,
                extensions: new Dictionary<string, object?> { ["code"] = "TopologyImpactCoverageUnavailable" });
        }
    }

    private static async Task<IResult> ApplyCoverageAsync(
        TopologyImpactApplyRequest request, IPlatformFoundationStore service, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await service.ApplyTopologyEdgeDisableAsync(request, context.RequestAborted));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidTopologyImpactApply" });
        }
        catch (SafeEditConflictException error) when (error.Code == SafeEditConflictCodes.StaleReadVersion)
        {
            return Results.Conflict(new { code = error.Code });
        }
        catch (Exception exception) when (exception is TopologyImpactPreviewUnavailableException or DbException or DbUpdateException or TimeoutException or InvalidOperationException)
        {
            return Results.Problem(
                title: "Topology impact apply is unavailable.",
                statusCode: StatusCodes.Status503ServiceUnavailable,
                extensions: new Dictionary<string, object?> { ["code"] = "TopologyImpactApplyUnavailable" });
        }
    }

    private static IResult Unavailable() => Results.Problem(
        title: "Topology impact preview is unavailable.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        extensions: new Dictionary<string, object?> { ["code"] = "TopologyImpactPreviewUnavailable" });
}
