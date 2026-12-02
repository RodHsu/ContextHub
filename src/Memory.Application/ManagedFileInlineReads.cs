using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Memory.Application;

public enum ManagedFileInlineReadOutcome
{
    Unavailable,
    UseTransferGateway,
    Available
}

public sealed record ManagedFileInlineReadResult(ManagedFileInlineReadOutcome Outcome, byte[]? EncodedContent = null);

public interface IManagedFileInlineReadService
{
    Task<ManagedFileInlineReadResult> ReadAsync(string projectId, Guid fileId, Guid versionId, string purpose, CancellationToken cancellationToken);
}

public sealed class ManagedFileInlineReadService(
    IManagedFileDisclosureService disclosure,
    IManagedFileDownloadService downloads,
    IManagedTransferService transfers,
    IOptions<ManagedTransferOptions> options) : IManagedFileInlineReadService
{
    public async Task<ManagedFileInlineReadResult> ReadAsync(
        string projectId, Guid fileId, Guid versionId, string purpose, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = operation.Token;
        try
        {
            var metadata = await disclosure.ReadContentMetadataAsync(projectId, fileId, versionId, purpose, token);
            if (metadata?.SizeBytes is not > 0 || metadata.FileId != fileId || metadata.FileVersionId != versionId ||
                metadata.ContentSha256 is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit))
                return new(ManagedFileInlineReadOutcome.Unavailable);

            var maximum = Math.Min(options.Value.NormalizedInlineMcpMaxBytes, options.Value.NormalizedMaxRangeBytes);
            if (metadata.SizeBytes.Value > maximum)
                return new(ManagedFileInlineReadOutcome.UseTransferGateway);

            var session = await downloads.CreateAsync(fileId, versionId,
                new(projectId, purpose, $"mcp-inline-{Guid.NewGuid():N}"), token);
            var length = (int)metadata.SizeBytes.Value;
            if (session is null || session.MaxBytes != length || session.FileId != fileId || session.FileVersionId != versionId)
                return new(ManagedFileInlineReadOutcome.Unavailable);

            return await CopyVerifiedAsync(session, digest, length, token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new(ManagedFileInlineReadOutcome.Unavailable);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or KeyNotFoundException or CryptographicException or
            ManagedObjectReadUnavailableException or ManagedObjectContentMissingException ||
            exception is InvalidOperationException { Message: "Managed object is not available for transfer." or "Managed object content is unavailable." })
        {
            return new(ManagedFileInlineReadOutcome.Unavailable);
        }
    }

    private async Task<ManagedFileInlineReadResult> CopyVerifiedAsync(
        LogicalFileDownloadSessionResult session, string expectedDigest, int length, CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        try
        {
            using var destination = new MemoryStream(buffer, writable: true);
            destination.SetLength(0);
            var copied = await transfers.CopyRangeAsync(
                new(session.SessionId, session.Capability, session.Revision, $"mcp-inline-{Guid.NewGuid():N}", 0, length),
                destination, cancellationToken);
            if (copied != length || destination.Length != length ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(buffer), Convert.FromHexString(expectedDigest)))
                return new(ManagedFileInlineReadOutcome.Unavailable);

            var encoded = new byte[Base64.GetMaxEncodedToUtf8Length(length)];
            if (Base64.EncodeToUtf8(buffer, encoded, out var consumed, out var written) != OperationStatus.Done ||
                consumed != length || written != encoded.Length)
            {
                CryptographicOperations.ZeroMemory(encoded);
                return new(ManagedFileInlineReadOutcome.Unavailable);
            }
            return new(ManagedFileInlineReadOutcome.Available, encoded);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}
