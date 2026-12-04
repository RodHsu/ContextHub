using Memory.Application;

namespace Memory.Infrastructure;

// Supplied by the internal runner from the original schedule, not from its wake-up time.
internal sealed record ScheduledGovernanceDispatchWindow(DateTimeOffset PlannedAt, DateTimeOffset CompletionDeadline)
{
    internal DateTimeOffset NextTriggerAt => PlannedAt.AddMinutes(10);
}

// The isolated runner supplies metadata admitted by review. This adapter is not registered
// on the public Scheduled surface and does not authorize or construct a review plan.
internal sealed record ScheduledGovernanceReviewedInsight(
    string RunId, Guid InsightId, ConversationInsightSemanticEvidence Evidence, string RequestHash)
{
    internal ScheduledGovernanceInsightEffect Effect =>
        new(Evidence.ProjectId, InsightId, Evidence.MemoryId, Evidence.InsightUpdatedAt, RequestHash);
}

internal sealed record ScheduledGovernancePreparedDispatch(
    ScheduledGovernanceReviewedInsight Review, ScheduledGovernancePreparedInsight Prepared);

internal sealed record ScheduledGovernanceDispatchResult(
    ConversationInsightSkipOutcome Outcome, ScheduledGovernanceClaimReceipt? Receipt);

internal sealed class ScheduledGovernanceClaimedInsightDispatch(
    MemoryDbContext dbContext, IRequestActorAccessor actorAccessor,
    IConversationAutomationService conversation, ScheduledGovernanceResourceClaimStore claims,
    ScheduledGovernanceClaimedInsightReader reader)
{
    internal async Task<ScheduledGovernancePreparedDispatch?> TryPrepareAsync(
        ScheduledGovernanceReviewedInsight review, ScheduledGovernanceDispatchWindow window, Guid workerId,
        Func<ConversationInsightResult, CancellationToken, Task<ConversationInsightSemanticEvidence?>> prepare,
        CancellationToken cancellationToken)
    {
        RequireAuthorizedActor(review);
        if (window.CompletionDeadline <= window.PlannedAt)
            throw new ArgumentException("The completion deadline must follow the planned trigger.", nameof(window));

        var claimed = await reader.TryReadAsync(review.Evidence.ProjectId, review.InsightId, workerId, review.RunId,
            window.NextTriggerAt, window.CompletionDeadline, cancellationToken, window.PlannedAt);
        if (claimed is null)
            return null;

        var prepared = await reader.PrepareForWriteAsync(claimed, window.NextTriggerAt, async (insight, token) =>
        {
            if (insight.UpdatedAt != review.Evidence.InsightUpdatedAt)
                return null;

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
            var commit = new ScheduledGovernanceClaimedInsightCommit(dbContext, claims, lease.Owner, dispatch.Review.Effect, lease);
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

    internal Task<ScheduledGovernanceClaimReceipt?> FindReceiptAsync(
        ScheduledGovernanceReviewedInsight review, Guid workerId, CancellationToken cancellationToken)
    {
        var actor = RequireAuthorizedActor(review);
        return claims.FindInsightReceiptAsync(new(actor.TenantId!.Value, actor.UserId!.Value, workerId, review.RunId),
            review.Effect, cancellationToken);
    }

    private ContextHubRequestActor RequireAuthorizedActor(ScheduledGovernanceReviewedInsight review)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.ScheduledGovernance);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        if (review.InsightId == Guid.Empty || review.Evidence.MemoryId == Guid.Empty ||
            review.Evidence.InsightUpdatedAt.UtcTicks <= 0 || review.RequestHash is not { Length: 64 } ||
            !review.RequestHash.All(char.IsAsciiHexDigitLower) || string.IsNullOrWhiteSpace(review.RunId) ||
            review.RunId.Length > 128 || review.RunId != review.RunId.Trim() ||
            string.IsNullOrWhiteSpace(review.Evidence.ProjectId) ||
            review.Evidence.ProjectId.Trim() == ProjectContext.AllProjectIdsSentinel)
            throw new ArgumentException("An exact reviewed effect and scheduled run are required.", nameof(review));

        ActorAuthorization.EnsureProjectAllowed(actor, ProjectContext.Normalize(review.Evidence.ProjectId), write: true);
        return actor;
    }
}
