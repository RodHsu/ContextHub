using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Memory.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.Infrastructure;

public sealed class ManagedObjectStorageOptions
{
    public const string SectionName = "ManagedStorage";
    public bool Enabled { get; set; }
    public string RootPath { get; set; } = string.Empty;
}

public sealed class ManagedFileKeyAuthorityOptions
{
    public const string SectionName = "ManagedFileKeyAuthority";
    public string CurrentKeyId { get; set; } = string.Empty;
    public Dictionary<string, string> Keys { get; set; } = new(StringComparer.Ordinal);
}

public sealed class AesGcmManagedFileKeyAuthority(IOptions<ManagedFileKeyAuthorityOptions> options) : IManagedFileKeyAuthority
{
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    public WrappedManagedKey Wrap(Guid objectId, int generation, ReadOnlySpan<byte> plaintextKey)
    {
        var settings = options.Value;
        var keyId = RequireCurrentKeyId(settings);
        var kek = ReadKey(settings, keyId);
        var ciphertext = new byte[plaintextKey.Length];
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var tag = new byte[TagBytes];
        try
        {
            using var aes = new AesGcm(kek, TagBytes);
            aes.Encrypt(nonce, plaintextKey, ciphertext, tag, BuildAad(objectId, generation, keyId));
            return new WrappedManagedKey(keyId, ciphertext, nonce, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    public byte[] Unwrap(Guid objectId, int generation, WrappedManagedKey wrappedKey)
    {
        ValidateWrapped(wrappedKey);
        var kek = ReadKey(options.Value, wrappedKey.KeyId);
        var plaintext = new byte[wrappedKey.Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(kek, TagBytes);
            aes.Decrypt(wrappedKey.Nonce, wrappedKey.Ciphertext, wrappedKey.Tag, plaintext, BuildAad(objectId, generation, wrappedKey.KeyId));
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new CryptographicException("Managed key authority could not authenticate the wrapped key material.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    public WrappedManagedKey Rewrap(Guid objectId, int generation, WrappedManagedKey wrappedKey)
    {
        var plaintext = Unwrap(objectId, generation, wrappedKey);
        try
        {
            return Wrap(objectId, generation, plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public void EnsureRotationKeys(string sourceKeyId, string targetKeyId)
    {
        var settings = options.Value;
        if (RequireCurrentKeyId(settings) != targetKeyId)
            throw new CryptographicException("The configured managed file key does not match the rotation target.");

        CryptographicOperations.ZeroMemory(ReadKey(settings, sourceKeyId));
        CryptographicOperations.ZeroMemory(ReadKey(settings, targetKeyId));
    }

    private static string RequireCurrentKeyId(ManagedFileKeyAuthorityOptions settings)
    {
        var keyId = settings.CurrentKeyId?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(keyId)) throw new CryptographicException("Managed file Key Authority is not configured.");
        return keyId;
    }

    private static byte[] ReadKey(ManagedFileKeyAuthorityOptions settings, string keyId)
    {
        if (!settings.Keys.TryGetValue(keyId, out var encoded) || string.IsNullOrWhiteSpace(encoded))
        {
            throw new CryptographicException("Managed file Key Authority does not contain the required key version.");
        }
        try
        {
            var key = Convert.FromBase64String(encoded);
            if (key.Length != 32)
            {
                CryptographicOperations.ZeroMemory(key);
                throw new CryptographicException("Managed file Key Authority key material is invalid.");
            }
            return key;
        }
        catch (FormatException)
        {
            throw new CryptographicException("Managed file Key Authority key material is invalid.");
        }
    }

    private static byte[] BuildAad(Guid objectId, int generation, string keyId)
        => Encoding.UTF8.GetBytes(string.Join('|', "ContextHub.ManagedFile.KEK", 1, objectId, generation, keyId));

    private static void ValidateWrapped(WrappedManagedKey value)
    {
        if (string.IsNullOrWhiteSpace(value.KeyId) || value.Ciphertext.Length != 32 || value.Nonce.Length != NonceBytes || value.Tag.Length != TagBytes)
        {
            throw new CryptographicException("Wrapped managed key metadata is invalid.");
        }
    }
}

public sealed class FileSystemManagedObjectStore(IOptions<ManagedObjectStorageOptions> options) : IManagedObjectStore
{
    public Task PutChunkAsync(string storageId, int chunkIndex, ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken)
        => PutChunkAsync(new ManagedChunkAddress(storageId, chunkIndex), ciphertext, cancellationToken);

    public async Task PutChunkAsync(ManagedChunkAddress address, ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? temporary = null;
        try
        {
            var path = ResolveChunkPath(address, createDirectory: true);
            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".pending";
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                temporary = temporaryPath;
                await stream.WriteAsync(ciphertext, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: false);
            temporary = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            throw new ManagedObjectWriteUnavailableException();
        }
        finally
        {
            if (temporary is not null)
            {
                TryDelete(temporary);
            }
        }
    }

    public Task<int> ReadChunkAsync(string storageId, int chunkIndex, Memory<byte> destination, CancellationToken cancellationToken)
        => ReadChunkAsync(new ManagedChunkAddress(storageId, chunkIndex), destination, cancellationToken);

    public async Task<int> ReadChunkAsync(ManagedChunkAddress address, Memory<byte> destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ResolveChunkPath(address, createDirectory: false);
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var total = 0;
            while (total < destination.Length)
            {
                var read = await stream.ReadAsync(destination[total..], cancellationToken);
                if (read == 0) break;
                total += read;
            }
            if (stream.ReadByte() != -1) throw new ManagedObjectContentIntegrityException();
            return total;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            EnsureStoreRootAvailable();
            throw new FileNotFoundException("Managed object content is unavailable.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new IOException("Managed object storage operation failed.");
        }
    }

    public Task<bool> ChunkExistsAsync(string storageId, int chunkIndex, CancellationToken cancellationToken)
        => ChunkExistsAsync(new ManagedChunkAddress(storageId, chunkIndex), cancellationToken);

    public Task<bool> ChunkExistsAsync(ManagedChunkAddress address, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(EntryExists(ResolveChunkPath(address, createDirectory: false), isDirectory: false));
    }

    public Task DeleteObjectAsync(string storageId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = ResolveObjectDirectory(storageId, createDirectory: false);
        if (!EntryExists(directory, isDirectory: true)) return Task.CompletedTask;

        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // A previous attempt can finish deleting this immutable storage identity
            // while a retry is in progress. Confirm absence against the reachable store.
        }

        if (EntryExists(directory, isDirectory: true))
            throw new IOException("Managed object storage operation failed.");
        return Task.CompletedTask;
    }

    private bool EntryExists(string path, bool isDirectory)
    {
        try
        {
            if (((File.GetAttributes(path) & FileAttributes.Directory) != 0) == isDirectory)
                return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            EnsureStoreRootAvailable();
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new IOException("Managed object storage operation failed.");
        }

        throw new IOException("Managed object storage operation failed.");
    }

    private void EnsureStoreRootAvailable()
    {
        // Only treat an object as absent after checking that its storage root is reachable.
        try
        {
            if ((File.GetAttributes(Path.GetFullPath(options.Value.RootPath)) & FileAttributes.Directory) != 0)
                return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new IOException("Managed object storage is unavailable.");
        }

        throw new IOException("Managed object storage is unavailable.");
    }

    private string ResolveChunkPath(ManagedChunkAddress address, bool createDirectory)
    {
        if (address.ChunkIndex < 0 || address.AttemptId == Guid.Empty)
            throw new InvalidOperationException("Managed object chunk address is invalid.");
        var fileName = address.AttemptId is { } attemptId
            ? $"{address.ChunkIndex:D10}.{attemptId:N}.bin"
            : $"{address.ChunkIndex:D10}.bin";
        return Path.Combine(ResolveObjectDirectory(address.StorageId, createDirectory), fileName);
    }

    private string ResolveObjectDirectory(string storageId, bool createDirectory)
    {
        var settings = options.Value;
        if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.RootPath)) throw new IOException("Managed object storage is unavailable.");
        if (storageId.Length != 64 || storageId.Any(ch => !Uri.IsHexDigit(ch))) throw new InvalidOperationException("Managed object storage identity is invalid.");
        var root = Path.GetFullPath(settings.RootPath);
        var directory = Path.GetFullPath(Path.Combine(root, storageId[..2], storageId));
        if (!directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Managed object storage identity is invalid.");
        if (createDirectory) Directory.CreateDirectory(directory);
        return directory;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

public sealed class ManagedObjectReclaimHostedService(
    IManagedObjectReclaimReconciler reconciler,
    IOptions<ManagedTransferOptions> options,
    ILogger<ManagedObjectReclaimHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DurablePhysicalReclamationEnabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Clamp(options.Value.ReconciliationIntervalMinutes, 5, 1440)));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var result = await reconciler.RunAsync(stoppingToken);
                logger.LogInformation("Managed object reclaim checked {Checked}; completed {Completed}; deferred {Deferred}; failed {Failed}.",
                    result.Checked, result.Completed, result.Deferred, result.Failed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Managed object reclaim batch failed closed.");
            }
        }
    }
}

public sealed class ManagedObjectReconciliationHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<ManagedTransferOptions> options,
    ILogger<ManagedObjectReconciliationHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Clamp(options.Value.ReconciliationIntervalMinutes, 5, 1440)));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await ReconcileOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    internal async Task ReconcileOnceAsync(CancellationToken stoppingToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        ManagedObjectReconciliationResult result;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            result = await scope.ServiceProvider.GetRequiredService<IManagedObjectReconciliationService>().RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Provider exceptions can contain private paths and provider connection details.
            ReportMetrics(null, startedAt);
            logger.LogError("Managed object reconciliation failed closed. Outcome: {Outcome}.", "Failed");
            return;
        }

        ReportMetrics(result, startedAt);
        var level = result.Missing > 0 ? LogLevel.Warning : LogLevel.Information;
        logger.Log(level, "Managed object reconciliation checked {Checked}; orphaned {Orphaned}; missing {Missing}. Outcome: {Outcome}.",
            result.Checked, result.Orphaned, result.Missing, "Succeeded");
    }

    private static void ReportMetrics(ManagedObjectReconciliationResult? result, long startedAt)
    {
        try
        {
            ManagedStorageReconciliationMetrics.RecordPresence(result, Stopwatch.GetElapsedTime(startedAt));
        }
        catch (Exception)
        {
            // A metrics observer must not prevent the original reconciliation result from being reported.
        }
    }
}

public sealed class ManagedFileReconciliationHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<ManagedTransferOptions> options,
    ILogger<ManagedFileReconciliationHostedService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(
            TimeSpan.FromMinutes(Math.Clamp(options.Value.ReconciliationIntervalMinutes, 5, 1440)), timeProvider ?? TimeProvider.System);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await ReconcileOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task ReconcileOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var projections = await scope.ServiceProvider.GetRequiredService<IManagedFileProjectionReconciler>().RunAsync(stoppingToken);
            stoppingToken.ThrowIfCancellationRequested();
            if (!projections.IsComplete)
            {
                logger.LogWarning("Managed file reconciliation repaired {ProjectionCount} projections, deferred {DeferredCount} and failed {FailedCount}. Primary deletion deferred.",
                    projections.Repaired, projections.Deferred, projections.Failed);
                return;
            }

            var deletions = await scope.ServiceProvider.GetRequiredService<IManagedFileDeletionReconciler>().RunAsync(stoppingToken);
            logger.LogInformation("Managed file reconciliation repaired {ProjectionCount} projections and completed {DeletionCount} primary deletions. Outcome: {Outcome}.",
                projections.Repaired, deletions, "Succeeded");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // File storage exceptions may contain provider locations or connection details.
            logger.LogError("Managed file reconciliation failed closed. Outcome: {Outcome}.", "Failed");
        }
    }
}

public sealed class CanonicalTagReconciliationHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<ManagedTransferOptions> options,
    ILogger<CanonicalTagReconciliationHostedService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(
            TimeSpan.FromMinutes(Math.Clamp(options.Value.ReconciliationIntervalMinutes, 5, 1440)), timeProvider ?? TimeProvider.System);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await ReconcileOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task ReconcileOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var tags = await scope.ServiceProvider.GetRequiredService<ICanonicalTagBackgroundReconciler>().RunAsync(stoppingToken);
            logger.LogInformation("Canonical tag reconciliation processed {TagCount} rows. Outcome: {Outcome}.", tags, "Succeeded");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogError("Canonical tag reconciliation failed. Outcome: {Outcome}.", "Failed");
        }
    }
}
