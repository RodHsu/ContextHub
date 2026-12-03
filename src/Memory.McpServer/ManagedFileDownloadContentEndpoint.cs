using System.Buffers;
using System.Security.Cryptography;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Memory.McpServer;

internal static class ManagedFileDownloadContentEndpoint
{
    private const int MaxBufferedRangeBytes = 4 * 1024 * 1024;
    private const int MaxFileNameLength = 200;

    public static async Task DownloadAsync(
        Guid fileId, Guid fileVersionId, CreateLogicalFileDownloadRequest request, HttpContext context,
        [FromServices] IManagedFileReadService files, [FromServices] IManagedFileDownloadService downloads,
        [FromServices] IManagedTransferService transfers, [FromServices] IApplicationDbContext dbContext,
        [FromServices] IOptions<ManagedTransferOptions> options,
        [FromServices] TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var response = context.Response;
        SetSafeHeaders(response);
        if (fileId == Guid.Empty || fileVersionId == Guid.Empty || string.IsNullOrWhiteSpace(request.ProjectId) ||
            request.ProjectId.Trim().Length > 512 || string.IsNullOrWhiteSpace(request.Purpose) || request.Purpose.Trim().Length > 200 ||
            string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Trim().Length > 200)
        {
            await WriteFailureAsync(context, StatusCodes.Status400BadRequest, "Invalid managed file download request.");
            return;
        }

        try
        {
            var visible = await files.GetVersionAsync(request.ProjectId, fileId, fileVersionId, cancellationToken);
            if (visible is null || visible.FileId != fileId || visible.FileVersionId != fileVersionId ||
                !ProjectContext.Matches(visible.ProjectId, request.ProjectId))
            {
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var settings = options.Value;
            var session = await downloads.CreateAsync(fileId, fileVersionId, request, cancellationToken);
            if (session is null)
            {
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (session.FileId != fileId || session.FileVersionId != fileVersionId ||
                session.Operation != ManagedTransferOperation.Download || session.Revision <= 0 ||
                session.SessionId == Guid.Empty || session.MaxBytes <= 0 || session.ChunkBytes <= 0 ||
                string.IsNullOrWhiteSpace(session.Capability))
            {
                await WriteFailureAsync(context, StatusCodes.Status503ServiceUnavailable, "Managed file download is unavailable.");
                return;
            }

            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(SafeDownloadName(visible.FileName));
            response.Headers.ContentDisposition = disposition.ToString();
            response.ContentType = "application/octet-stream";
            response.ContentLength = session.MaxBytes;
            await CopyCommittedRangesAsync(session, response.Body, transfers, dbContext, settings, timeProvider, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            await WriteFailureAsync(context, StatusCodes.Status404NotFound);
        }
        catch (ArgumentException)
        {
            await WriteFailureAsync(context, StatusCodes.Status400BadRequest, "Invalid managed file download request.");
        }
        catch (ManagedObjectContentMissingException)
        {
            await WriteFailureAsync(context, StatusCodes.Status409Conflict, "Managed file content is unavailable.", "ContentMissing");
        }
        catch (ManagedObjectContentIntegrityException)
        {
            await WriteFailureAsync(context, StatusCodes.Status409Conflict, "Managed file content failed validation.", "IntegrityFailure");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (Exception)
        {
            await WriteFailureAsync(context, StatusCodes.Status503ServiceUnavailable, "Managed file download is unavailable.");
        }
    }

    private static async Task CopyCommittedRangesAsync(
        LogicalFileDownloadSessionResult session, Stream destination, IManagedTransferService transfers,
        IApplicationDbContext dbContext, ManagedTransferOptions settings, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var rangeBytes = Math.Min(Math.Min(settings.NormalizedMaxRangeBytes, MaxBufferedRangeBytes), session.ChunkBytes);
        var firstRangeStarted = timeProvider.GetTimestamp();
        var burstBytes = Math.Max(session.ChunkBytes, settings.NormalizedMaxRangeBytes);
        var bytesPerSecond = settings.NormalizedMaxBytesPerSecond;
        var requestPrefix = $"file-download-{Guid.NewGuid():N}";
        var revision = session.Revision;
        var buffer = ArrayPool<byte>.Shared.Rent(rangeBytes);
        try
        {
            using var slice = new MemoryStream(buffer, 0, rangeBytes, writable: true);
            long offset = 0;
            while (offset < session.MaxBytes)
            {
                var length = (int)Math.Min(rangeBytes, session.MaxBytes - offset);
                var totalBytes = offset + length;
                var remaining = session.ExpiresAt - timeProvider.GetUtcNow();
                if (remaining <= TimeSpan.Zero)
                    throw new UnauthorizedAccessException();

                // The transfer's one-second floor and burst allowance apply before its sustained limit.
                if (totalBytes > Math.Max(burstBytes, bytesPerSecond))
                {
                    var due = TimeSpan.FromSeconds((double)totalBytes / bytesPerSecond);
                    var delay = due - timeProvider.GetElapsedTime(firstRangeStarted);
                    if (delay >= remaining)
                        throw new UnauthorizedAccessException();
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, timeProvider, cancellationToken);
                }

                slice.SetLength(0);
                slice.Position = 0;
                var copied = await transfers.CopyRangeAsync(new(session.SessionId, session.Capability, revision,
                    FormattableString.Invariant($"{requestPrefix}-{offset}"), offset, length), slice, cancellationToken);
                // Each range has committed. Detach its receipt and session before processing the next range.
                dbContext.ClearTrackedChanges();
                if (copied != length || slice.Length != length)
                    throw new InvalidOperationException("Managed range did not complete.");

                // CopyRangeAsync returns only after its accounting transaction commits.
                await destination.WriteAsync(buffer.AsMemory(0, length), cancellationToken);
                CryptographicOperations.ZeroMemory(buffer.AsSpan(0, length));
                offset = totalBytes;
                revision = checked(revision + 1);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string SafeDownloadName(string name)
    {
        var lastSeparator = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
        var leaf = new string(name[(lastSeparator + 1)..].Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (leaf.Length > MaxFileNameLength)
        {
            var end = char.IsHighSurrogate(leaf[MaxFileNameLength - 1]) ? MaxFileNameLength - 1 : MaxFileNameLength;
            leaf = leaf[..end];
        }
        return string.IsNullOrWhiteSpace(leaf) || leaf is "." or ".." ? "download.bin" : leaf;
    }

    private static void SetSafeHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers.XContentTypeOptions = "nosniff";
    }

    private static Task WriteFailureAsync(HttpContext context, int status, string? title = null, string? code = null)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return Task.CompletedTask;
        }

        var response = context.Response;
        response.ContentLength = null;
        response.ContentType = null;
        response.Headers.Remove(HeaderNames.ContentDisposition);
        return title is null
            ? Results.StatusCode(status).ExecuteAsync(context)
            : Results.Problem(statusCode: status, title: title,
                extensions: code is null ? null : new Dictionary<string, object?> { ["code"] = code }).ExecuteAsync(context);
    }
}
