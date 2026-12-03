using System.Security.Cryptography;
using Memory.Application;

namespace Memory.McpServer;

public static class ManagedFileKeyRotationEndpoints
{
    public static RouteGroupBuilder MapManagedFileKeyRotationEndpoints(this RouteGroupBuilder files, bool requireAuthentication)
    {
        var rotation = files.MapGroup("/key-rotation").RequireScopeIfEnabled(requireAuthentication, SecurityScopes.SecurityManage);
        rotation.MapPost("/preview", (ManagedFileKeyRotationRequest request, IManagedFileKeyRotationService service, HttpContext context) =>
            ExecuteAsync(context, ct => service.PreviewAsync(request, ct)));
        rotation.MapPost(string.Empty, (ApplyManagedFileKeyRotationRequest request, IManagedFileKeyRotationService service, HttpContext context) =>
            ExecuteAsync(context, ct => service.ApplyAsync(request, ct)));
        return files;
    }

    private static async Task<IResult> ExecuteAsync<T>(HttpContext context, Func<CancellationToken, Task<T>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await operation(context.RequestAborted));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Forbid();
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { code = "InvalidManagedFileKeyRotationRequest" });
        }
        catch (CryptographicException)
        {
            return Results.Conflict(new { code = "ManagedFileKeyRotationUnavailable" });
        }
        catch (ManagedFileKeyRotationRequestConflictException)
        {
            return Results.Conflict(new { code = "ManagedFileKeyRotationRequestConflict" });
        }
    }
}
