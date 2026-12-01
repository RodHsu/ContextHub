using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.Application;

public interface IManagedObjectReclaimReconciler
{
    Task<ManagedObjectReclaimBatchResult> RunAsync(CancellationToken cancellationToken);
}

public sealed record ManagedObjectReclaimBatchResult(int Checked, int Completed, int Deferred, int Failed);

internal sealed class ManagedObjectReclaimReconciler(
    IServiceScopeFactory scopeFactory,
    ManagedObjectReclaimWorker worker,
    IClock clock,
    ILogger<ManagedObjectReclaimReconciler> logger) : IManagedObjectReclaimReconciler
{
    internal const int PageSize = 8;

    private Guid? claimCursor;
    private Guid? primaryCursor;
    private Guid? stagedCursor;

    public async Task<ManagedObjectReclaimBatchResult> RunAsync(CancellationToken cancellationToken)
    {
        Candidate[] candidates;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var now = clock.UtcNow;
            var unclaimed = ManagedObjectLifecycle.Unclaimed(db)
                .Where(x => x.SecurityDomain == ManagedObjectSecurityDomain.ManagedFile);
            var claims = await ReadPageAsync(db.ManagedObjectReclaimClaims.AsNoTracking()
                .Where(x => x.UpdatedAt <= now && (x.LeaseExpiresAt == null || x.LeaseExpiresAt <= now))
                .Select(x => new Candidate { ObjectId = x.ManagedObjectId, Kind = x.Kind }), claimCursor, cancellationToken);
            var primary = await ReadPageAsync(unclaimed.Where(x =>
                    db.FileDeletionRecords.Any(ticket => ticket.ManagedObjectId == x.Id &&
                        ticket.State == FileDeletionState.PhysicalDeletePending && !ticket.LegalHold &&
                        !ticket.ReferenceBlocked && (ticket.RetainUntil == null || ticket.RetainUntil <= now)))
                .Select(x => new Candidate { ObjectId = x.Id, Kind = ManagedObjectReclaimKind.FilePrimary }), primaryCursor, cancellationToken);
            var staged = await ReadPageAsync(unclaimed.Where(x => x.State == ManagedObjectState.Staged &&
                    x.StagedUntil <= now && x.TombstonedAt == null)
                .Select(x => new Candidate { ObjectId = x.Id, Kind = ManagedObjectReclaimKind.StagedExpiry }), stagedCursor, cancellationToken);
            claimCursor = claims.Next;
            primaryCursor = primary.Next;
            stagedCursor = staged.Next;
            candidates = [.. claims.Items, .. primary.Items, .. staged.Items];
        }

        var completed = 0;
        var deferred = 0;
        var failed = 0;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var outcome = candidate.Kind switch
                {
                    ManagedObjectReclaimKind.FilePrimary => await worker.ReclaimFilePrimaryAsync(candidate.ObjectId, cancellationToken),
                    ManagedObjectReclaimKind.StagedExpiry => await worker.ReclaimStagedExpiryAsync(candidate.ObjectId, cancellationToken),
                    _ => ManagedObjectReclaimOutcome.Deferred
                };
                switch (outcome)
                {
                    case ManagedObjectReclaimOutcome.Completed: completed++; break;
                    case ManagedObjectReclaimOutcome.Deferred: deferred++; break;
                    case ManagedObjectReclaimOutcome.RetryableFailure: failed++; break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                failed++;
                logger.LogError("Managed object reclaim of kind {Kind} failed closed with {ExceptionType}.",
                    candidate.Kind, exception.GetType().Name);
            }
        }
        return new ManagedObjectReclaimBatchResult(candidates.Length, completed, deferred, failed);
    }

    private static async Task<Page> ReadPageAsync(IQueryable<Candidate> candidates, Guid? cursor, CancellationToken ct)
    {
        if (cursor is Guid after)
            candidates = candidates.Where(x => x.ObjectId.CompareTo(after) > 0);

        // One extra row tells the next tick whether to continue forward or start a new pass.
        var rows = await candidates.OrderBy(x => x.ObjectId).Take(PageSize + 1).ToArrayAsync(ct);
        return rows.Length <= PageSize ? new(rows, null) : new(rows[..PageSize], rows[PageSize - 1].ObjectId);
    }

    private sealed class Candidate
    {
        public required Guid ObjectId { get; init; }
        public required ManagedObjectReclaimKind Kind { get; init; }
    }

    private sealed record Page(Candidate[] Items, Guid? Next);
}
