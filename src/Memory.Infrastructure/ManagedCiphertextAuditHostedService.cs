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
                await using var scope = scopeFactory.CreateAsyncScope();
                var audit = scope.ServiceProvider.GetRequiredService<IManagedCiphertextAuditService>();
                var result = await audit.RunAsync(stoppingToken);
                if (result is { Status: ManagedCiphertextAuditTickStatus.PassFinished, Totals: { } totals })
                    logger.LogInformation("Managed ciphertext audit pass finished. Verified={Verified} Missing={Missing} IntegrityFailures={IntegrityFailures} InvalidManifests={InvalidManifests} DeferredObjects={DeferredObjects} ObservedBytes={ObservedBytes}.",
                        totals.VerifiedChunks, totals.MissingChunks, totals.IntegrityFailures, totals.InvalidManifests,
                        totals.DeferredObjects, totals.ObservedBytes);
                else if (result.Status == ManagedCiphertextAuditTickStatus.StorageUnavailable)
                    logger.LogWarning("Managed ciphertext audit will retry after a storage read was unavailable.");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // Provider and database messages can include private identifiers or locations.
                logger.LogWarning("Managed ciphertext audit could not record progress.");
            }
        }
    }
}
