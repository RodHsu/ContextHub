using Memory.Application;

namespace Memory.Worker;

public sealed class JobWorker(
    IBackgroundJobProcessor processor,
    ICacheVersionStore cacheStore,
    ILogger<JobWorker> logger) : BackgroundService
{
    private const int InitialIdleWaitSeconds = 2;
    private const int MaximumIdleWaitSeconds = 30;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idleWaitSeconds = InitialIdleWaitSeconds;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var job = await processor.ProcessNextAsync(stoppingToken);
                if (job is null)
                {
                    // PostgreSQL remains the durable queue if Redis misses a notification.
                    var signaled = await cacheStore.WaitForJobSignalAsync(TimeSpan.FromSeconds(idleWaitSeconds), stoppingToken);
                    idleWaitSeconds = signaled
                        ? InitialIdleWaitSeconds
                        : Math.Min(idleWaitSeconds * 2, MaximumIdleWaitSeconds);
                    continue;
                }

                idleWaitSeconds = InitialIdleWaitSeconds;
                logger.LogInformation("Processed background job {JobId} with status {JobStatus}", job.Id, job.Status);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Background job loop failed.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
