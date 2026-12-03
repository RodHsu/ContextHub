using System.Buffers;
using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Memory.Dashboard.Services;

internal static class DashboardFileDownloadEndpoints
{
    internal static RouteHandlerBuilder MapDashboardFileDownload(this IEndpointRouteBuilder routes)
        => routes.MapPost("/files/{fileId:guid}/versions/{versionId:guid}/download", DownloadAsync).RequireAuthorization();

    private static async Task DownloadAsync(Guid fileId, Guid versionId, [FromForm] FileDownloadForm form,
        HttpContext context, IDashboardFileDownloadClient client)
    {
        var ct = context.RequestAborted;
        var project = form.ProjectId?.Trim();
        var purpose = form.Purpose?.Trim();
        context.Response.Headers.CacheControl = "no-store";
        if (fileId == Guid.Empty || versionId == Guid.Empty || string.IsNullOrEmpty(project) || project.Length > 512 ||
            string.IsNullOrEmpty(purpose) || purpose.Length > 200)
        {
            WriteFailure(context, retry: false);
            return;
        }

        try
        {
            var account = DashboardExportAccount.Require(context.User);
            using var response = await client.OpenManagedFileDownloadAsync(project, fileId, versionId, purpose, account, ct);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                WriteFailure(context, retry: response.StatusCode is HttpStatusCode.TooManyRequests ||
                    (int)response.StatusCode >= StatusCodes.Status500InternalServerError);
                return;
            }

            var headers = response.Content.Headers;
            if (headers.ContentLength is not > 0 || headers.ContentType?.MediaType != "application/octet-stream" ||
                headers.ContentDisposition is not { DispositionType: "attachment" } attachment || headers.ContentEncoding.Count != 0)
            {
                WriteFailure(context, retry: true);
                return;
            }

            var downloadName = SafeAttachmentName(attachment.FileNameStar ?? attachment.FileName, versionId);
            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(downloadName);
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await CopyAsync(context, source, headers.ContentLength.Value, disposition, ct);
        }
        catch (UnauthorizedAccessException)
        {
            WriteFailure(context, retry: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            WriteFailure(context, retry: true);
        }
    }

    private static async Task CopyAsync(HttpContext context, Stream source, long length, ContentDispositionHeaderValue disposition,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var first = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), cancellationToken);
            if (first == 0) throw new EndOfStreamException();
            var response = context.Response;
            response.ContentType = "application/octet-stream";
            response.ContentLength = length;
            response.Headers.ContentDisposition = disposition.ToString();
            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers["X-Accel-Buffering"] = "no";

            await response.Body.WriteAsync(buffer.AsMemory(0, first), cancellationToken);
            for (var remaining = length - first; remaining > 0;)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
                if (read == 0) throw new EndOfStreamException();
                await response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static void WriteFailure(HttpContext context, bool retry)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }
        context.Response.Clear();
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Redirect(retry ? "/files?downloadStatus=retry" : "/files?downloadStatus=unavailable");
    }

    private static string SafeAttachmentName(string? value, Guid versionId)
    {
        if (string.IsNullOrWhiteSpace(value)) return $"file-{versionId:N}";
        var name = new string(value.Trim('"').Take(200)
            .Select(character => char.IsControl(character) || "\\/:*?\"<>|".Contains(character) ? '_' : character).ToArray())
            .Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(name) ? $"file-{versionId:N}" : name;
    }

    public sealed record FileDownloadForm(string? ProjectId, string? Purpose);
}
