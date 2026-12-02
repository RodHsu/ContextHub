using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Memory.Application;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Memory.McpServer;

internal static class ManagedFileMcpResources
{
    private const string Prefix = "managed-file://";
    private const string MimeType = "application/octet-stream";
    private static readonly ConcurrencyLimiter ConcurrentReads = new(new ConcurrencyLimiterOptions { PermitLimit = 4, QueueLimit = 0 });
    private static readonly PartitionedRateLimiter<ContextHubRequestActor> TenantReads =
        PartitionedRateLimiter.Create<ContextHubRequestActor, Guid>(actor =>
            RateLimitPartition.GetFixedWindowLimiter(actor.TenantId!.Value, _ => NewReadWindow(120)));
    private static readonly PartitionedRateLimiter<ContextHubRequestActor> ActorReads =
        PartitionedRateLimiter.Create<ContextHubRequestActor, (Guid TenantId, Guid UserId)>(actor =>
            RateLimitPartition.GetFixedWindowLimiter((actor.TenantId!.Value, actor.UserId!.Value), _ => NewReadWindow(30)));

    internal static bool Handles(string uri) => uri.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    internal static ResourceTemplate CreateTemplate() => new()
    {
        Name = "managed_file_content",
        Title = "Managed file content",
        UriTemplate = Prefix + "{projectId}/{fileId}/{fileVersionId}{?purpose}",
        Description = "Read a small, authorized managed file version. Larger versions use the authenticated Transfer Gateway.",
        MimeType = MimeType
    };

    internal static async ValueTask<ReadResourceResult> ReadAsync(
        string resourceUri, IServiceProvider services, CancellationToken cancellationToken)
    {
        var queryDelimiter = resourceUri.IndexOf('?');
        if (resourceUri.Length > 8192 || resourceUri.Contains('#') || queryDelimiter <= Prefix.Length)
            throw InvalidResource();

        var segments = resourceUri[Prefix.Length..queryDelimiter].Split('/');
        if (segments.Length != 3 || !Guid.TryParseExact(segments[1], "D", out var fileId) || fileId == Guid.Empty ||
            !Guid.TryParseExact(segments[2], "D", out var versionId) || versionId == Guid.Empty)
            throw InvalidResource();

        var project = Uri.UnescapeDataString(segments[0]).Trim();
        if (project.Length is 0 or > 512 || project.Any(char.IsControl) ||
            project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal) ||
            ProjectContext.IsShared(project) || ProjectContext.IsUser(project) || ProjectContext.Matches(project, ProjectContext.DefaultProjectId))
            throw InvalidResource();

        var parameters = QueryHelpers.ParseQuery(resourceUri[queryDelimiter..]);
        if (parameters.Count != 1 || !parameters.TryGetValue("purpose", out var values) || values.Count != 1)
            throw InvalidResource();
        var purpose = values[0]?.Trim();
        if (string.IsNullOrEmpty(purpose) || purpose.Length > 200 || purpose.Any(char.IsControl))
            throw InvalidResource();

        var response = services.GetRequiredService<IHttpContextAccessor>().HttpContext?.Response ?? throw InvalidResource();
        var actor = services.GetRequiredService<IRequestActorAccessor>().Current;
        try { ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead); }
        catch (UnauthorizedAccessException) { throw InvalidResource(); }

        var concurrent = ConcurrentReads.AttemptAcquire();
        var responseOwnsLease = false;
        try
        {
            if (!concurrent.IsAcquired) throw ResourceBusy();
            using var perActor = ActorReads.AttemptAcquire(actor);
            if (!perActor.IsAcquired) throw ResourceBusy();
            using var perTenant = TenantReads.AttemptAcquire(actor);
            if (!perTenant.IsAcquired) throw ResourceBusy();

            var service = services.GetRequiredService<IManagedFileInlineReadService>();
            var read = await service.ReadAsync(project, fileId, versionId, purpose, cancellationToken);
            if (read.Outcome == ManagedFileInlineReadOutcome.UseTransferGateway)
                throw new McpProtocolException("This file exceeds the inline limit. Use the authenticated Transfer Gateway.", McpErrorCode.InvalidParams);
            if (read.Outcome != ManagedFileInlineReadOutcome.Available || read.EncodedContent is not { Length: > 0 } blob)
                throw InvalidResource();

            // The SDK serializes the encoded bytes after the handler returns.
            try
            {
                response.OnCompleted(static state =>
                {
                    var (bytes, lease) = ((byte[], RateLimitLease))state;
                    CryptographicOperations.ZeroMemory(bytes);
                    lease.Dispose();
                    return Task.CompletedTask;
                }, (blob, concurrent));
                responseOwnsLease = true;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(blob);
                throw;
            }
            return new ReadResourceResult
            {
                Contents = [new BlobResourceContents { Uri = resourceUri, MimeType = MimeType, Blob = blob }]
            };
        }
        finally
        {
            if (!responseOwnsLease)
                concurrent.Dispose();
        }
    }

    private static McpProtocolException InvalidResource()
        => new("Managed file resource is unavailable.", McpErrorCode.InvalidParams);

    private static McpProtocolException ResourceBusy()
        => new("Managed file resource is busy. Retry later.", McpErrorCode.InternalError);

    private static FixedWindowRateLimiterOptions NewReadWindow(int permits) => new()
    {
        PermitLimit = permits,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true
    };
}
