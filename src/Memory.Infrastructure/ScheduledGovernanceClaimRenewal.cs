namespace Memory.Infrastructure;

internal sealed class ScheduledGovernanceClaimRenewal(ScheduledGovernanceResourceClaimStore claims, TimeProvider timeProvider)
{
    internal async Task<T?> PrepareAsync<T>(ScheduledGovernanceResourceLease lease,
        Func<CancellationToken, Task<T?>> prepare, CancellationToken cancellationToken, TimeSpan? interval = null)
        where T : class
    {
        var cadence = interval ?? ScheduledGovernanceResourceClaimStore.DefaultRenewalInterval;
        if (cadence <= TimeSpan.Zero || cadence >= lease.Duration)
            throw new ArgumentOutOfRangeException(nameof(interval), "Renewal must run within the lease duration.");

        var remaining = lease.CompletionDeadline - timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
            return null;

        using var deadline = new CancellationTokenSource(remaining, timeProvider);
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        using var stopRenewal = CancellationTokenSource.CreateLinkedTokenSource(preparation.Token);
        try
        {
            if (!await claims.TryRenewAsync(lease, preparation.Token))
                return null;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var renewal = RenewUntilStoppedAsync();
        T? result;
        try
        {
            result = await prepare(preparation.Token);
        }
        catch (OperationCanceledException) when (preparation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            result = null;
        }
        finally
        {
            await stopRenewal.CancelAsync();
            await renewal;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (result is null || preparation.IsCancellationRequested)
            return null;

        // The caller can now rotate the claim or enter its write transaction without
        // racing a heartbeat operating on the original fences.
        return await claims.TryRenewAsync(lease, cancellationToken) ? result : null;

        async Task RenewUntilStoppedAsync()
        {
            using var timer = new PeriodicTimer(cadence, timeProvider);
            try
            {
                while (await timer.WaitForNextTickAsync(stopRenewal.Token))
                {
                    if (await claims.TryRenewAsync(lease, stopRenewal.Token))
                        continue;

                    await preparation.CancelAsync();
                    return;
                }
            }
            catch (OperationCanceledException) when (stopRenewal.IsCancellationRequested)
            {
                // Preparing work has finished or its deadline/caller has cancelled it.
            }
            catch
            {
                await preparation.CancelAsync();
                throw;
            }
        }
    }
}
