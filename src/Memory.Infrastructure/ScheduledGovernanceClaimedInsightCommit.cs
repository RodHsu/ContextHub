using Memory.Application;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Memory.Infrastructure;

internal sealed class ScheduledGovernanceClaimedInsightCommit(
    MemoryDbContext dbContext, ScheduledGovernanceResourceClaimStore store,
    ScheduledGovernanceClaimOwner owner, ScheduledGovernanceInsightEffect effect,
    ScheduledGovernanceResourceLease? lease = null,
    ScheduledGovernanceReviewedInsight? review = null) : IScheduledGovernanceInsightCommit
{
    internal ScheduledGovernanceClaimReceipt? Receipt { get; private set; }

    public async Task<bool> TryReplayAsync(ContextHubRequestActor actor, string runId, Guid insightId, string projectId,
        DateTimeOffset reviewedUpdatedAt, Guid evidenceMemoryId, CancellationToken cancellationToken)
    {
        Receipt = null;
        if (!MatchesEffect(actor, runId, insightId, projectId, reviewedUpdatedAt, evidenceMemoryId))
            return false;

        Receipt = await ScheduledGovernanceResourceClaimStore.ReadInsightReceiptAsync(GetTransaction(), owner, effect, cancellationToken);
        return Receipt is not null;
    }

    public async Task<bool> TryCommitAsync(ContextHubRequestActor actor, string runId, Guid insightId, string projectId,
        DateTimeOffset reviewedUpdatedAt, Guid evidenceMemoryId, Func<CancellationToken, Task> write,
        CancellationToken cancellationToken)
    {
        Receipt = null;
        if (lease is null || lease.Owner != owner ||
            !MatchesEffect(actor, runId, insightId, projectId, reviewedUpdatedAt, evidenceMemoryId))
            return false;

        var transaction = GetTransaction();
        if (review is not null)
        {
            await review.EnsureWriteGrantAsync(dbContext, cancellationToken);
            await ScheduledGovernanceResourceClaimStore.EnsureRequestIdentityAsync(transaction, review, cancellationToken);
        }

        Receipt = await store.TryCompleteInsightAsync(transaction, lease, effect, async token =>
        {
            await write(token);
            return ScheduledGovernanceClaimOutcome.Applied;
        }, cancellationToken, review?.MaxMutations);
        return Receipt is not null;
    }

    private bool MatchesEffect(ContextHubRequestActor actor, string runId, Guid insightId, string projectId,
        DateTimeOffset reviewedUpdatedAt, Guid evidenceMemoryId) =>
        actor.TenantId == owner.TenantId && actor.UserId == owner.UserId &&
        string.Equals(runId, owner.RunId, StringComparison.Ordinal) && insightId == effect.InsightId &&
        ProjectContext.Matches(projectId, effect.ProjectId) && reviewedUpdatedAt == effect.ReviewedUpdatedAt &&
        evidenceMemoryId == effect.EvidenceMemoryId;

    private NpgsqlTransaction GetTransaction() =>
        dbContext.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction
        ?? throw new InvalidOperationException("The original Insight transaction is unavailable.");
}
