using Memory.Application;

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
    ScheduledGovernanceClaimedInsightReader reader, IGovernanceRunReceiptService receipts)
{
    internal async Task<ScheduledGovernancePreparedDispatch?> TryPrepareAsync(
        ScheduledGovernanceReviewedInsight review, ScheduledGovernanceDispatchWindow window, Guid workerId,
        Func<ConversationInsightResult, CancellationToken, Task<ConversationInsightSemanticEvidence?>> prepare,
        CancellationToken cancellationToken)
    {
        var actor = RequireAuthorizedActor(review);
        if (window.CompletionDeadline <= window.PlannedAt)
            throw new ArgumentException("The completion deadline must follow the planned trigger.", nameof(window));

        var claimed = await reader.TryReadAsync(review.Evidence.ProjectId, review.InsightId, workerId, review.RunId,
            window.NextTriggerAt, window.CompletionDeadline, cancellationToken, window.PlannedAt);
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

    internal async Task EnsureRequestIdentityAsync(ScheduledGovernanceReviewedInsight review, CancellationToken cancellationToken)
    {
        RequireAuthorizedActor(review);
        await using var decision = await review.AcquireCurrentDecisionAsync(receipts, cancellationToken);
        await review.EnsureWriteGrantAsync(dbContext, cancellationToken);
        await claims.EnsureRequestIdentityAsync(review, cancellationToken);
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
