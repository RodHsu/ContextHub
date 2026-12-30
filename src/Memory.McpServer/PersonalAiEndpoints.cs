using Memory.Application;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Memory.McpServer;

internal static class PersonalAiEndpoints
{
    public static void MapPersonalAi(this WebApplication app)
    {
        var routes = app.MapGroup("/api/personal-ai").RequireAuthorization()
            .WithMetadata(new DashboardCookieSessionBinding(Required: true), new RequestSizeLimitAttribute(64 * 1024));
        routes.AddEndpointFilter(async (invocation, next) =>
        {
            var http = invocation.HttpContext;
            var actor = http.RequestServices.GetRequiredService<IRequestActorAccessor>().Current;
            if (!PersonalMfaEndpoints.IsDashboardCookieActor(http, actor) || !actor.HasScope(SecurityScopes.MemoryRead))
                return Results.StatusCode(403);
            try { return await next(invocation); }
            catch (UnauthorizedAccessException) { return Results.StatusCode(403); }
            catch (PersonalAiException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (DbUpdateException) { return Results.Conflict(new { error = "version_conflict" }); }
        });
        routes.MapGet("", (PersonalAiService service, CancellationToken ct) => service.StateAsync(ct));
        foreach (var action in new[] { "save", "preview", "test" })
            routes.MapPost("/" + action, (PersonalAiSave request, PersonalAiService service, CancellationToken ct)
                => service.ConfigureAsync(action, request, ct));
        foreach (var action in new[] { "pause", "revoke", "run" })
            routes.MapPost("/" + action, async (PersonalAiCommand request, PersonalAiService service, CancellationToken ct) =>
            {
                await service.CommandAsync(action, request, ct);
                return await service.StateAsync(ct);
            });
        routes.MapPost("/proposals/{id:guid}/{action}", async (Guid id, string action, PersonalAiCommand request,
            PersonalAiService service, CancellationToken ct) =>
        {
            await service.DecideAsync(id, action, request.Version, ct);
            return await service.StateAsync(ct);
        });
    }
}
