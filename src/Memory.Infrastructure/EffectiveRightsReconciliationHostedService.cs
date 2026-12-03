using Memory.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Memory.Infrastructure;

internal sealed class EffectiveRightsReconciliationHostedService(
    IEffectiveRightsEvaluator evaluator,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<EffectiveRightsReconciliationHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan BatchTimeout = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await ReconcileAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning("Effective rights cache reconciliation could not read revisions ({ErrorType}).",
                    exception.GetType().Name);
            }
        }
    }

    private Task ReconcileAsync(CancellationToken stoppingToken)
    {
        if (evaluator is not EffectiveRightsEvaluator cache)
            return Task.CompletedTask;

        return cache.ReconcileCacheBatchAsync(async (scopes, cancellationToken) =>
        {
            using var timeout = new CancellationTokenSource(BatchTimeout, timeProvider);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            await using var scope = scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            context.Database.SetCommandTimeout(QueryTimeout);
            var revisions = await context.ReadEffectiveRightsRevisionsAsync(scopes, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return revisions;
        }, stoppingToken);
    }
}
