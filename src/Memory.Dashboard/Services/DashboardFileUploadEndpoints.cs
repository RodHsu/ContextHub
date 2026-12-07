using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;

namespace Memory.Dashboard.Services;

internal static class DashboardFileUploadEndpoints
{
    private const int MaxAdmissionBodyBytes = 16 * 1024;
    private const int MaxChunkBytes = 16 * 1024 * 1024;
    private const int MaxTicketCharacters = 8192;
    private const string UploadTicketHeader = "X-Upload-Ticket";
    private const string UploadRevisionHeader = "X-Upload-Revision";
    private const string UploadStateConflict = "UploadStateConflict";
    private const string UploadUnavailable = "UploadUnavailable";

    private static readonly JsonSerializerOptions BodyJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static RouteGroupBuilder MapDashboardFileUploads(this IEndpointRouteBuilder routes)
    {
        var uploads = routes.MapGroup("/files/uploads").RequireAuthorization();
        uploads.AddEndpointFilter(ValidateUploadRequestAsync);
        uploads.MapPost("/admit", AdmitAsync);
        uploads.MapPut("/chunks/{index:int}", WriteChunkAsync);
        uploads.MapPost("/status", ReadStatusAsync);
        uploads.MapPost("/cancel", CancelAsync);
        uploads.MapPost("/complete", CompleteAsync);
        return uploads;
    }

    private static async ValueTask<object?> ValidateUploadRequestAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        var verificationTokens = context.Request.Headers["RequestVerificationToken"];
        if (verificationTokens.Count != 1 || string.IsNullOrWhiteSpace(verificationTokens[0]))
            return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");
        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");
        }

        try
        {
            return await next(invocation);
        }
        catch (UnauthorizedAccessException)
        {
            return Error(StatusCodes.Status404NotFound, UploadUnavailable);
        }
        catch (BadHttpRequestException)
        {
            return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");
        }
        catch (IOException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Error(StatusCodes.Status503ServiceUnavailable, UploadUnavailable);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Error(StatusCodes.Status503ServiceUnavailable, UploadUnavailable);
        }
        catch (HttpRequestException exception)
        {
            return exception.StatusCode switch
            {
                HttpStatusCode.BadRequest => Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest"),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                    => Error(StatusCodes.Status404NotFound, UploadUnavailable),
                HttpStatusCode.Conflict => Error(StatusCodes.Status409Conflict, UploadStateConflict),
                HttpStatusCode.RequestEntityTooLarge => Error(StatusCodes.Status413PayloadTooLarge, "InvalidUploadRequest"),
                HttpStatusCode.TooManyRequests => Error(StatusCodes.Status429TooManyRequests, UploadUnavailable),
                _ => Error(StatusCodes.Status503ServiceUnavailable, UploadUnavailable)
            };
        }
    }

    private static async Task<IResult> AdmitAsync(HttpContext context, IDashboardFileUploadClient client, IDataProtectionProvider dataProtection)
    {
        var account = DashboardExportAccount.Require(context.User);
        if (!context.Request.HasJsonContentType() || context.Request.ContentLength > MaxAdmissionBodyBytes)
            return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");

        var bytes = new byte[MaxAdmissionBodyBytes + 1];
        var length = await context.Request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, context.RequestAborted);
        if (length > MaxAdmissionBodyBytes)
            return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");

        UploadAdmissionBody? body;
        try
        {
            body = JsonSerializer.Deserialize<UploadAdmissionBody>(bytes.AsSpan(0, length), BodyJson);
        }
        catch (JsonException)
        {
            return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");
        }

        if (body is null || !TryGetPlan(body, out var plan))
            return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");

        ManagedFileUploadAdmissionResult result;
        try
        {
            result = await client.AdmitAsync(new(plan.ProjectId, plan.FileName, plan.PlaintextSha256, plan.PlaintextLength,
                plan.Purpose, OperationKey("admit", plan.RequestId)), account, context.RequestAborted);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            return Error(StatusCodes.Status409Conflict, "UploadAdmissionConsumed");
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return Error(StatusCodes.Status429TooManyRequests, "UploadAdmissionLimited");
        }

        if (result.Outcome == ManagedFileUploadAdmissionOutcome.ExactDuplicate && result.FileId is Guid fileId &&
            fileId != Guid.Empty && result.FileVersionId is Guid versionId && versionId != Guid.Empty)
        {
            return Results.Ok(new { outcome = result.Outcome.ToString(), fileId, fileVersionId = versionId });
        }
        if (result.Outcome == ManagedFileUploadAdmissionOutcome.RequiresSemanticPurposeDecision)
            return Results.Ok(new { outcome = result.Outcome.ToString() });

        var session = result.Upload;
        if (result.Outcome != ManagedFileUploadAdmissionOutcome.UploadRequired || session is null ||
            session.Operation != ManagedTransferOperation.Upload || session.SessionId == Guid.Empty ||
            session.Object is null || session.Object.ObjectId == Guid.Empty || string.IsNullOrWhiteSpace(session.Capability) ||
            session.MaxBytes != plan.PlaintextLength || session.Revision <= 0 || session.ChunkBytes is <= 0 or > MaxChunkBytes ||
            session.MaxBytesPerSecond <= 0 || session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return Error(StatusCodes.Status503ServiceUnavailable, UploadUnavailable);
        }

        var protectedPlan = new UploadTicket(account.TenantId, account.UserId, plan, session.SessionId, session.Object.ObjectId,
            session.Capability, session.Revision, session.ChunkBytes);
        var ticket = Protector(dataProtection).Protect(JsonSerializer.Serialize(protectedPlan, BodyJson), session.ExpiresAt);
        if (ticket.Length > MaxTicketCharacters)
            return Error(StatusCodes.Status503ServiceUnavailable, UploadUnavailable);
        return Results.Ok(new
        {
            outcome = result.Outcome.ToString(),
            ticket,
            chunkBytes = session.ChunkBytes,
            maxBytesPerSecond = session.MaxBytesPerSecond,
            revision = session.Revision,
            expiresAt = session.ExpiresAt
        });
    }

    private static async Task<IResult> WriteChunkAsync(int index, HttpContext context, IDashboardFileUploadClient client,
        IDataProtectionProvider dataProtection)
    {
        var account = DashboardExportAccount.Require(context.User);
        var ticket = ReadTicket(context.Request, dataProtection, account);
        if (ticket is null)
            return Error(StatusCodes.Status404NotFound, UploadUnavailable);
        var offset = (long)index * ticket.ChunkBytes;
        if (index < 0 || offset >= ticket.Plan.PlaintextLength || TryReadSha256(context.Request.Headers["X-Content-SHA256"].ToString()) is not { } digest ||
            !TryReadRevision(context.Request, out var revision))
        {
            return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");
        }

        // The dedicated session accepts only contiguous offsets. This also makes a lost response
        // recoverable from the authorized used-byte count without exposing internal chunk identifiers.
        if (revision < ticket.InitialRevision || revision - ticket.InitialRevision != index)
            return Error(StatusCodes.Status409Conflict, UploadStateConflict);
        var length = (int)Math.Min(ticket.ChunkBytes, ticket.Plan.PlaintextLength - offset);
        if (context.Request.ContentLength != length)
            return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");

        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var read = await context.Request.Body.ReadAtLeastAsync(buffer.AsMemory(0, length), length, false, context.RequestAborted);
            if (read != length || await context.Request.Body.ReadAsync(new byte[1], context.RequestAborted) != 0)
                return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");
            if (Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, length))) != digest)
                return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");

            using var content = new MemoryStream(buffer, 0, length, writable: false);
            var receipt = await client.WriteChunkAsync(ticket.SessionId, ticket.Capability, revision, OperationKey("chunk", ticket.Plan.RequestId, index),
                index, digest, content, length, account, context.RequestAborted);
            if (receipt.SessionId != ticket.SessionId || receipt.Revision <= revision || receipt.Revision - revision != 1 ||
                receipt.BytesTransferred != length)
            {
                return Error(StatusCodes.Status503ServiceUnavailable, UploadUnavailable);
            }
            return Results.Ok(new { revision = receipt.Revision, bytesTransferred = receipt.BytesTransferred });
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static async Task<IResult> ReadStatusAsync(HttpContext context, IDashboardFileUploadClient client, IDataProtectionProvider dataProtection)
    {
        var account = DashboardExportAccount.Require(context.User);
        var ticket = ReadTicket(context.Request, dataProtection, account);
        if (ticket is null)
            return Error(StatusCodes.Status404NotFound, UploadUnavailable);

        var status = await client.ReadStatusAsync(ticket.SessionId, ticket.Capability, account, context.RequestAborted);
        return IsValidStatus(ticket, status)
            ? Results.Ok(new { status.State, status.Revision, status.UsedBytes, status.TotalBytes })
            : Error(StatusCodes.Status409Conflict, UploadStateConflict);
    }

    private static async Task<IResult> CompleteAsync(HttpContext context, IDashboardFileUploadClient client, IDataProtectionProvider dataProtection)
    {
        var account = DashboardExportAccount.Require(context.User);
        var ticket = ReadTicket(context.Request, dataProtection, account);
        if (ticket is null)
            return Error(StatusCodes.Status404NotFound, UploadUnavailable);
        if (!TryReadRevision(context.Request, out var revision))
            return Error(StatusCodes.Status400BadRequest, "InvalidUploadRequest");

        var ct = context.RequestAborted;
        var plan = ticket.Plan;
        var status = await client.ReadStatusAsync(ticket.SessionId, ticket.Capability, account, ct);
        if (!IsValidStatus(ticket, status) || status.UsedBytes != plan.PlaintextLength)
            return Error(StatusCodes.Status409Conflict, UploadStateConflict);
        if (status.State == nameof(ManagedTransferSessionState.Active))
        {
            if (status.Revision != revision)
                return Error(StatusCodes.Status409Conflict, UploadStateConflict);
            var completion = await client.CompleteAsync(ticket.SessionId, ticket.Capability, revision, OperationKey("complete", plan.RequestId), account, ct);
            if (completion.SessionId != ticket.SessionId || completion.Revision <= revision ||
                completion.Revision - revision != 1 || completion.BytesTransferred != 0)
            {
                return Error(StatusCodes.Status503ServiceUnavailable, UploadUnavailable);
            }
            status = await client.ReadStatusAsync(ticket.SessionId, ticket.Capability, account, ct);
        }
        else if (revision != status.Revision && (revision > status.Revision || status.Revision - revision != 1))
        {
            return Error(StatusCodes.Status409Conflict, UploadStateConflict);
        }

        if (!IsValidStatus(ticket, status) || status.State != nameof(ManagedTransferSessionState.Completed) ||
            status.UsedBytes != plan.PlaintextLength || TryReadSha256(status.PlaintextSha256) != plan.PlaintextSha256)
        {
            return Error(StatusCodes.Status409Conflict, UploadStateConflict);
        }

        var result = await client.RegisterAsync(new(ticket.ManagedObjectId, plan.FileName, plan.ContentType, plan.Purpose,
            OperationKey("register", plan.RequestId), plan.ProjectId, plan.Intent, plan.ExistingFileId), account, ct);
        return result.Outcome switch
        {
            ManagedFileCreateOutcome.Created or ManagedFileCreateOutcome.ExactDuplicate when
                result.FileId is Guid fileId && fileId != Guid.Empty &&
                result.FileVersionId is Guid versionId && versionId != Guid.Empty &&
                (result.Outcome != ManagedFileCreateOutcome.Created ||
                 plan.Intent != ManagedFileCreateIntent.CreateNewVersion || fileId == plan.ExistingFileId)
                => Results.Ok(new { outcome = result.Outcome.ToString(), fileId, fileVersionId = versionId }),
            ManagedFileCreateOutcome.PossibleExistingFile or ManagedFileCreateOutcome.RequiresSemanticPurposeDecision
                => Results.Ok(new { outcome = result.Outcome.ToString() }),
            _ => Error(StatusCodes.Status503ServiceUnavailable, UploadUnavailable)
        };
    }

    private static async Task<IResult> CancelAsync(HttpContext context, IDashboardFileUploadClient client, IDataProtectionProvider dataProtection)
    {
        var account = DashboardExportAccount.Require(context.User);
        var ticket = ReadTicket(context.Request, dataProtection, account);
        if (ticket is null)
            return Error(StatusCodes.Status404NotFound, UploadUnavailable);

        await client.CancelAsync(ticket.SessionId, ticket.Capability, account, context.RequestAborted);
        return Results.Ok(new { state = nameof(ManagedTransferSessionState.Revoked) });
    }

    private static bool IsValidStatus(UploadTicket ticket, ManagedUploadStatusResult status)
    {
        if (status.SessionId != ticket.SessionId || status.Revision < ticket.InitialRevision ||
            status.TotalBytes != ticket.Plan.PlaintextLength || status.UsedBytes < 0 || status.UsedBytes > status.TotalBytes ||
            status.State is not (nameof(ManagedTransferSessionState.Active) or nameof(ManagedTransferSessionState.Completed)))
        {
            return false;
        }
        var finalChunkBytes = status.UsedBytes % ticket.ChunkBytes;
        var completed = status.State == nameof(ManagedTransferSessionState.Completed);
        if ((finalChunkBytes != 0 || completed) && status.UsedBytes != status.TotalBytes)
            return false;
        var chunkWrites = status.UsedBytes / ticket.ChunkBytes + (finalChunkBytes == 0 ? 0 : 1);
        return status.Revision - ticket.InitialRevision == chunkWrites + (completed ? 1 : 0);
    }

    private static UploadTicket? ReadTicket(HttpRequest request, IDataProtectionProvider provider, DashboardExportAccount account)
    {
        var values = request.Headers[UploadTicketHeader];
        if (values.Count != 1 || values[0] is not { Length: > 0 and <= MaxTicketCharacters } opaque)
            return null;

        try
        {
            var json = Protector(provider).Unprotect(opaque, out _);
            var ticket = JsonSerializer.Deserialize<UploadTicket>(json, BodyJson);
            return ticket is not null && ticket.TenantId == account.TenantId && ticket.UserId == account.UserId ? ticket : null;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider provider)
        => provider.CreateProtector("ContextHub.Dashboard.ManagedFileUpload.v1").ToTimeLimitedDataProtector();

    private static bool TryReadRevision(HttpRequest request, out long revision)
        => long.TryParse(request.Headers[UploadRevisionHeader].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out revision) &&
           revision > 0;

    private static string? TryReadSha256(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit) ? value.ToLowerInvariant() : null;

    private static string OperationKey(string operation, string requestId, int? index = null)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(requestId)));
        return index is int chunkIndex
            ? FormattableString.Invariant($"dashboard-file-upload-{operation}-{digest}-{chunkIndex}")
            : $"dashboard-file-upload-{operation}-{digest}";
    }

    private static bool TryGetPlan(UploadAdmissionBody input, out UploadPlan plan)
    {
        plan = null!;
        var project = input.ProjectId?.Trim();
        var name = input.FileName?.Trim();
        var purpose = input.Purpose?.Trim();
        var requestId = input.RequestId?.Trim();
        var contentType = string.IsNullOrWhiteSpace(input.ContentType) ? "application/octet-stream" : input.ContentType.Trim();
        var digest = TryReadSha256(input.PlaintextSha256);
        if (!IsText(project, 512) || ProjectContext.Matches(project, ProjectContext.DefaultProjectId) ||
            project!.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal) ||
            !IsText(name, 512) || !IsText(purpose, 200) || !IsText(requestId, 200) ||
            !IsText(contentType, 200) || digest is null || input.PlaintextLength <= 0)
        {
            return false;
        }
        var intent = input.Intent switch
        {
            nameof(ManagedFileCreateIntent.CreateNewFile) when input.ExistingFileId is null => ManagedFileCreateIntent.CreateNewFile,
            nameof(ManagedFileCreateIntent.CreateNewVersion) when input.ExistingFileId is Guid fileId && fileId != Guid.Empty
                => ManagedFileCreateIntent.CreateNewVersion,
            _ => (ManagedFileCreateIntent?)null
        };
        if (intent is null)
            return false;

        plan = new(project, name!, contentType!, purpose!, digest, input.PlaintextLength, requestId!, intent.Value, input.ExistingFileId);
        return true;
    }

    private static bool IsText(string? value, int limit)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);

    private static IResult Error(int status, string code) => Results.Json(new { code }, statusCode: status);

    private sealed record UploadAdmissionBody(string? ProjectId, string? FileName, string? ContentType, string? Purpose,
        string? PlaintextSha256, long PlaintextLength, string? RequestId, string? Intent, Guid? ExistingFileId);

    private sealed record UploadPlan(string ProjectId, string FileName, string ContentType, string Purpose, string PlaintextSha256,
        long PlaintextLength, string RequestId, ManagedFileCreateIntent Intent, Guid? ExistingFileId);

    private sealed record UploadTicket(Guid TenantId, Guid UserId, UploadPlan Plan, Guid SessionId, Guid ManagedObjectId,
        string Capability, long InitialRevision, int ChunkBytes);
}
