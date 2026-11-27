using Memory.Application;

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
        }).RequireScopeIfEnabled(requireAuthentication, SecurityScopes.MemoryWrite);
        return files;
    }
}
