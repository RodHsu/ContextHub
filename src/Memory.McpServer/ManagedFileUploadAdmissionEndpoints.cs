using Memory.Application;
using Microsoft.AspNetCore.Mvc;

namespace Memory.McpServer;

public static class ManagedFileUploadAdmissionEndpoints
{
    public static RouteGroupBuilder MapManagedFileUploadAdmission(this RouteGroupBuilder files, bool requireAuthentication)
    {
        files.MapPost("/uploads/admission", async (AdmitManagedFileUploadRequest request,
            IManagedFileUploadAdmissionService service, HttpResponse response, CancellationToken ct) =>
        {
            response.Headers.CacheControl = "no-store";
            response.Headers.Pragma = "no-cache";
            try { return Results.Ok(await service.AdmitAsync(request, ct)); }
            catch (ArgumentException) { return Results.BadRequest(new { code = "InvalidUploadAdmission" }); }
            catch (UnauthorizedAccessException) { return Results.Forbid(); }
            catch (ManagedFileUploadAdmissionConsumedException) { return Results.Conflict(new { code = "UploadAdmissionConsumed" }); }
            catch (ManagedUploadQuotaExceededException)
            {
                return Results.Json(new { code = "UploadQuotaExceeded" }, statusCode: StatusCodes.Status429TooManyRequests);
            }
        }).RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        files.MapPost("/uploads/reuse", async (ConfirmManagedFileReuseRequest request,
            [FromServices] IManagedFileService service, HttpResponse response, CancellationToken ct) =>
        {
            response.Headers.CacheControl = "no-store";
            try { return Results.Ok(await service.ConfirmReuseAsync(request, ct)); }
            catch (ArgumentException) { return Results.BadRequest(new { code = "InvalidFileReuseQuery" }); }
            catch (UnauthorizedAccessException) { return Results.NotFound(); }
            catch (ManagedFileReuseConflictException conflict) { return Results.Conflict(new { code = conflict.Code }); }
        }).RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        return files;
    }
}
