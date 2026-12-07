using System.Data;
using Memory.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Memory.Infrastructure;

// Supplied by the internal runner from the original schedule, not from its wake-up time.
internal sealed record ScheduledGovernanceDispatchWindow(DateTimeOffset PlannedAt, DateTimeOffset CompletionDeadline)
{
    internal DateTimeOffset NextTriggerAt => PlannedAt.AddMinutes(10);
}

internal sealed record ScheduledGovernancePreparedDispatch(
    ScheduledGovernanceReviewedInsight Review, ScheduledGovernancePreparedInsight Prepared);

internal sealed record ScheduledGovernanceDispatchResult(
    ConversationInsightSkipOutcome Outcome, ScheduledGovernanceClaimReceipt? Receipt);

internal sealed class ScheduledGovernanceClaimedInsightDispatch(
    MemoryDbContext dbContext, IRequestActorAccessor actorAccessor,
    IConversationAutomationService conversation, ScheduledGovernanceResourceClaimStore claims,
    ScheduledGovernanceClaimedInsightReader reader, IGovernanceRunReceiptService receipts,
    IConversationAdjudicationService adjudication)
{
    internal async Task<ScheduledGovernancePreparedDispatch?> TryPrepareAsync(
        ScheduledGovernanceReviewedInsight review, ScheduledGovernanceDispatchWindow window, Guid workerId,
        Func<ConversationInsightResult, CancellationToken, Task<ConversationInsightSemanticEvidence?>> prepare,
        CancellationToken cancellationToken)
    {
        var actor = RequireAuthorizedActor(review);
        if (window.CompletionDeadline <= window.PlannedAt)
            throw new ArgumentException("The completion deadline must follow the planned trigger.", nameof(window));

        // A re-review can supersede the decision after staging. Hold the run lock through the claimed read.
        ScheduledGovernanceClaimedInsight? claimed;
        await using (await review.AcquireCurrentDecisionAsync(receipts, cancellationToken))
        {
            await review.EnsureWriteGrantAsync(dbContext, cancellationToken);
            claimed = await reader.TryReadAsync(review.Evidence.ProjectId, review.InsightId, workerId, review.RunId,
                window.NextTriggerAt, window.CompletionDeadline, cancellationToken, window.PlannedAt, review.Evidence.InsightUpdatedAt);
        }
        if (claimed is null)
            return null;

        var prepared = await reader.PrepareForWriteAsync(claimed, window.NextTriggerAt, async (insight, token) =>
        {
            await using (await review.AcquireCurrentDecisionAsync(receipts, token))
            {
                if (insight.UpdatedAt != review.Evidence.InsightUpdatedAt ||
                    !await review.MatchesClaimedEvidenceAsync(dbContext, actor, TimeProvider.System.GetUtcNow(), token))
                    return null;
            }

            var evidence = await prepare(insight, token);
            return evidence == review.Evidence ? evidence : null;
        }, cancellationToken);
        return prepared is null ? null : new(review, prepared);
    }

    internal async Task<ScheduledGovernanceDispatchResult> CompleteAsync(
        ScheduledGovernancePreparedDispatch dispatch, CancellationToken cancellationToken)
    {
        var actor = RequireAuthorizedActor(dispatch.Review);
        var lease = dispatch.Prepared.Lease;
        if (actor.TenantId != lease.Owner.TenantId || actor.UserId != lease.Owner.UserId)
            return new(ConversationInsightSkipOutcome.ClaimUnavailable, null);

        try
        {
            await using var decision = await dispatch.Review.AcquireCurrentDecisionAsync(receipts, cancellationToken);
            var commit = new ScheduledGovernanceClaimedInsightCommit(
                dbContext, claims, lease.Owner, Effect(dispatch.Review), lease, dispatch.Review);
            var outcome = await conversation.SkipClaimedInsightWithEvidenceAsync(
                new ConversationInsightGovernanceRequest(dispatch.Review.InsightId, dispatch.Review.RunId,
                    "Resolved against the reviewed durable evidence."),
                dispatch.Prepared.Evidence, commit, cancellationToken);
            return new(outcome, commit.Receipt);
        }
        finally
        {
            // A committed effect removes its claims atomically. Any claim left after
            // a declined or rolled-back attempt remains safely releasable by its owner.
            await reader.ReleaseAsync(lease);
        }
    }

    internal async Task<ScheduledGovernanceClaimReceipt?> FindReceiptAsync(
        ScheduledGovernanceReviewedInsight review, Guid workerId, CancellationToken cancellationToken)
    {
        var actor = RequireAuthorizedActor(review);
        await review.EnsureWriteGrantAsync(dbContext, cancellationToken);
        return await claims.FindInsightReceiptAsync(new(actor.TenantId!.Value, actor.UserId!.Value, workerId, review.RunId),
            Effect(review), cancellationToken);
    }

    internal async Task StageReviewedBatchAsync(
        IReadOnlyList<ScheduledGovernanceReviewedInsight> reviews, CancellationToken cancellationToken)
    {
        if (reviews.Count == 0)
            return;

        var first = reviews[0];
        if (reviews.Any(review => review.RunId != first.RunId || review.RequestHash != first.RequestHash ||
            review.SnapshotHash != first.SnapshotHash))
            throw new ArgumentException("The batch must bind to one scheduled review and request.", nameof(reviews));

        foreach (var review in reviews)
            RequireAuthorizedActor(review);

        await using var decision = await first.AcquireCurrentDecisionAsync(receipts, cancellationToken);
        foreach (var review in reviews.DistinctBy(review => ProjectContext.IdentityKey(review.Evidence.ProjectId)))
            await review.EnsureWriteGrantAsync(dbContext, cancellationToken);

        await claims.StageReviewedBatchAsync(reviews, cancellationToken);
    }

    internal Task<bool> WasAppliedByAnotherRunAsync(
        ScheduledGovernanceReviewedInsight review, Guid workerId, CancellationToken cancellationToken)
    {
        var actor = RequireAuthorizedActor(review);
        return claims.WasInsightAppliedByAnotherRunAsync(
            new(actor.TenantId!.Value, actor.UserId!.Value, workerId, review.RunId), Effect(review), cancellationToken);
    }

    internal async Task<bool> WasResolvedManuallyAsync(ScheduledGovernanceReviewedInsight review, CancellationToken cancellationToken)
    {
        var actor = RequireAuthorizedActor(review);
        await using var decision = await review.AcquireCurrentDecisionAsync(receipts, cancellationToken);
        await using var snapshot = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await review.EnsureWriteGrantAsync(dbContext, cancellationToken);
        var pending = await claims.ReadPendingInsightsAsync((NpgsqlTransaction)snapshot.GetDbTransaction(),
            actor.TenantId!.Value, actor.UserId!.Value, review.Evidence.ProjectId, cancellationToken, review.InsightId);
        if (pending.Count != 1 || pending[0].ReviewedUpdatedAt != review.Evidence.InsightUpdatedAt)
            return false;
        var closed = await adjudication.ReadVerifiedDeferredClosuresAsync(review.Evidence.ProjectId,
            new Dictionary<Guid, DateTimeOffset> { [review.InsightId] = pending[0].ReviewedUpdatedAt }, cancellationToken);
        return closed.Contains(review.InsightId);
    }

    internal async Task<IReadOnlyList<ScheduledGovernancePendingInsight>> ReadPendingInsightsAsync(
        string projectId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        if (projectId.Trim() == ProjectContext.AllProjectIdsSentinel)
            throw new ArgumentException("A concrete ProjectId is required.", nameof(projectId));

        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.ScheduledGovernance);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        if (!actor.IsAdmin || actor.TenantId is not { } tenantId || actor.UserId is not { } userId)
            throw new UnauthorizedAccessException("Scheduled governance requires a tenant owner or administrator.");

        var project = ProjectContext.Normalize(projectId);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: false);
        await using var snapshot = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var denied = await GovernanceProjectScopeResolver.ReadDeniedProjectsAsync(dbContext, tenantId, cancellationToken);
        if (denied.Contains(project))
            throw new UnauthorizedAccessException("The durable grant does not authorize reading this project.");

        var pending = await claims.ReadPendingInsightsAsync((NpgsqlTransaction)snapshot.GetDbTransaction(),
            tenantId, userId, project, cancellationToken);
        if (pending.Count == 0)
            return pending;

        var closed = await adjudication.ReadVerifiedDeferredClosuresAsync(project,
            pending.ToDictionary(item => item.InsightId, item => item.ReviewedUpdatedAt), cancellationToken);
        // Keep the ledger entries. A later reopen or evidence change must make them visible again.
        return pending.Where(item => !closed.Contains(item.InsightId)).ToArray();
    }

    private ContextHubRequestActor RequireAuthorizedActor(ScheduledGovernanceReviewedInsight review)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.ScheduledGovernance);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        if (!actor.IsAdmin || actor.TenantId != review.TenantId || actor.UserId != review.UserId)
            throw new UnauthorizedAccessException("The reviewed Insight belongs to a different scheduled governance actor.");

        ActorAuthorization.EnsureProjectAllowed(actor, ProjectContext.Normalize(review.Evidence.ProjectId), write: true);
        return actor;
    }

    private static ScheduledGovernanceInsightEffect Effect(ScheduledGovernanceReviewedInsight review) =>
        new(review.Evidence.ProjectId, review.InsightId, review.Evidence.MemoryId, review.Evidence.InsightUpdatedAt,
            review.RequestHash);
}
