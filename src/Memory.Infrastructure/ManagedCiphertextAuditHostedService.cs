using System.Diagnostics;
using Memory.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.Infrastructure;

internal sealed class ManagedCiphertextAuditHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<ManagedTransferOptions> transferOptions,
    IOptions<ManagedObjectStorageOptions> storageOptions,
    ILogger<ManagedCiphertextAuditHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!transferOptions.Value.CiphertextAuditEnabled) return;
        if (!storageOptions.Value.Enabled || transferOptions.Value.LegacyPhysicalReclamationEnabled)
        {
            logger.LogWarning("Managed ciphertext audit requires enabled storage and legacy physical reclamation disabled.");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await AuditOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    internal async Task AuditOnceAsync(CancellationToken stoppingToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var result = await RunAuditAsync(stoppingToken);
        try
        {
            ManagedStorageReconciliationMetrics.RecordCiphertext(result, Stopwatch.GetElapsedTime(startedAt));
        }
        catch (Exception)
        {
            // Metrics observers must not replace or suppress the audit outcome.
        }

        try
        {
            if (result is { Status: ManagedCiphertextAuditTickStatus.PassFinished, Totals: { } totals })
            {
                var level = totals.MissingChunks > 0 || totals.IntegrityFailures > 0 || totals.InvalidManifests > 0
                    ? LogLevel.Warning
                    : LogLevel.Information;
                logger.Log(level, "Managed ciphertext audit pass finished. Verified={Verified} Missing={Missing} IntegrityFailures={IntegrityFailures} InvalidManifests={InvalidManifests} DeferredObjects={DeferredObjects} ObservedBytes={ObservedBytes}.",
                    totals.VerifiedChunks, totals.MissingChunks, totals.IntegrityFailures, totals.InvalidManifests,
                    totals.DeferredObjects, totals.ObservedBytes);
            }
            else if (result?.Status == ManagedCiphertextAuditTickStatus.StorageUnavailable)
                logger.LogWarning("Managed ciphertext audit will retry after a storage read was unavailable.");
            else if (result is null)
                logger.LogWarning("Managed ciphertext audit could not record progress.");
        }
        catch (Exception)
        {
            // Logging providers must not stop subsequent ticks or expose private failure details.
        }
    }

    private async Task<ManagedCiphertextAuditTickResult?> RunAuditAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var audit = scope.ServiceProvider.GetRequiredService<IManagedCiphertextAuditService>();
            return await audit.RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
