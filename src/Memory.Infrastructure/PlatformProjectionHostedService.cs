using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Memory.Infrastructure;

/// <summary>
/// Best-effort scheduler for rebuildable monitoring projections. Failures are isolated from
/// authority writes: immutable outbox rows remain the replay source for a later incremental or
/// scheduled full run.
/// </summary>
public sealed class PlatformProjectionHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<PlatformProjectionHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private const int ScopePageSize = 500;
    private readonly string ownerId = $"platform-projection:{Environment.MachineName}:{Guid.NewGuid():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProjectAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Platform monitoring projection pass failed; authority commits remain available for replay.");
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task ProjectAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        (bool IsSystem, Guid Tenant, string ProjectKey)? cursor = null;
        while (true)
        {
            var scopes = dbContext.AuthorityOutboxEvents.AsNoTracking()
                .Select(x => new { x.TenantId, x.ProjectId })
                .Distinct()
                .GroupBy(x => new { x.TenantId, ProjectKey = EF.Functions.Collate(ProjectContext.IdentityKey(x.ProjectId), "C") })
                .Select(group => new { group.Key.TenantId, group.Key.ProjectKey, ProjectId = group.Min(x => x.ProjectId)! });
            if (cursor is { } previous)
            {
                scopes = scopes.Where(project => EF.Functions.GreaterThan(
                    ValueTuple.Create(project.TenantId == null, project.TenantId ?? Guid.Empty, project.ProjectKey),
                    ValueTuple.Create(previous.IsSystem, previous.Tenant, previous.ProjectKey)));
            }

            // The representative spelling may change when an alias is appended. Use the identity
            // for paging so an earlier insert waits for the next poll and no prior scope repeats.
            var projects = await scopes.OrderBy(project => project.TenantId == null)
                .ThenBy(project => project.TenantId ?? Guid.Empty)
                .ThenBy(project => project.ProjectKey)
                .Take(ScopePageSize)
                .ToArrayAsync(cancellationToken);
            foreach (var project in projects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await ProjectScopeAsync(project.TenantId, project.ProjectId, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Platform monitoring projection scope failed; authority commits remain available for replay.");
                }
            }

            if (projects.Length < ScopePageSize) break;
            var last = projects[^1];
            cursor = (last.TenantId == null, last.TenantId ?? Guid.Empty, last.ProjectKey);
        }
    }

    private async Task ProjectScopeAsync(Guid? tenantId, string projectId, CancellationToken cancellationToken)
    {
        // Dispose the failed scope before the next project can use its own change tracker.
        await using var scope = scopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IPlatformProjectionService>();
        var result = await service.TryRunScheduledAsync(
            new PlatformProjectionRunRequest(tenantId, projectId, PlatformBackgroundMode.Incremental, ownerId), cancellationToken);
        if (result is { Status: PlatformBackgroundRunStatus.Running })
        {
            // A bounded run deliberately yields at a checkpoint. The next poll resumes it
            // using the persisted cursor and a fresh fenced lease.
            logger.LogDebug("Platform projection checkpoint {RunId} for {ProjectId} at {Cursor}/{Boundary}.",
                result.RunId, projectId, result.Cursor, result.AuthoritySequenceBoundary);
        }
    }
}
