using Memory.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.Infrastructure;

public sealed class ManagedFileScanPolicyHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<ManagedFileScanPolicyOptions> scanPolicy,
    IOptions<ManagedTransferOptions> transferOptions,
    ILogger<ManagedFileScanPolicyHostedService> logger) : BackgroundService
{
    private ManagedFileScanPolicyCursor? continuation;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!scanPolicy.Value.Enabled) return;

        using var timer = new PeriodicTimer(
            TimeSpan.FromMinutes(Math.Clamp(transferOptions.Value.ReconciliationIntervalMinutes, 5, 1440)));
        try
        {
            do
            {
                await ReconcileOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task ReconcileOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<ManagedFileScanPolicyReconciler>()
                .RunBatchAsync(continuation, stoppingToken);
            continuation = result.Continuation;
            logger.LogInformation("Managed file scan policy marked {Count} versions for reassessment.", result.Marked);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogError("Managed file scan policy reconciliation failed.");
        }
    }
}
