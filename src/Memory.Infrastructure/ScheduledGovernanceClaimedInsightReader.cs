using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Memory.Infrastructure;

internal sealed class ScheduledGovernanceClaimedInsight(
    ConversationInsightResult insight, ScheduledGovernanceResourceLease lease)
{
    internal ConversationInsightResult Insight { get; } = insight;
    internal ScheduledGovernanceResourceLease Lease { get; } = lease;
}

internal sealed record ScheduledGovernancePreparedInsight(
    ConversationInsightSemanticEvidence Evidence, ScheduledGovernanceResourceLease Lease);

// This path accepts one candidate ID from the authorized queue. It does not expose
// content until the corresponding authority row has been claimed.
internal sealed class ScheduledGovernanceClaimedInsightReader(
    MemoryDbContext dbContext, IRequestActorAccessor actorAccessor,
    IConversationAutomationService conversation, ScheduledGovernanceResourceClaimStore claims, TimeProvider timeProvider)
{
    internal async Task<ScheduledGovernancePreparedInsight?> PrepareForWriteAsync(
        ScheduledGovernanceClaimedInsight claimed, DateTimeOffset nextPlannedTrigger,
        Func<ConversationInsightResult, CancellationToken, Task<ConversationInsightSemanticEvidence?>> prepare,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.ScheduledGovernance);
        if (actor.TenantId != claimed.Lease.Owner.TenantId || actor.UserId != claimed.Lease.Owner.UserId)
            return null;
        ActorAuthorization.EnsureProjectAllowed(actor, claimed.Insight.ProjectId, write: false);

        var handedOff = false;
        try
        {
            var renewal = new ScheduledGovernanceClaimRenewal(claims, timeProvider);
            var evidence = await renewal.PrepareAsync(claimed.Lease, token => prepare(claimed.Insight, token), cancellationToken);
            if (evidence is null || !ProjectContext.Matches(evidence.ProjectId, claimed.Insight.ProjectId) ||
                evidence.InsightUpdatedAt != claimed.Insight.UpdatedAt)
                return null;

            var resource = new ScheduledGovernanceClaimTarget(
                claimed.Insight.ProjectId, ScheduledGovernanceResourceKind.MemoryItem, evidence.MemoryId);
            var lease = await claims.TryExtendAsync(claimed.Lease, [resource], nextPlannedTrigger, cancellationToken);
            if (lease is null)
                return null;

            handedOff = true;
            return new(evidence, lease);
        }
        finally
        {
            if (!handedOff)
                await ReleaseAsync(claimed.Lease);
        }
    }

    internal async Task<ScheduledGovernanceClaimedInsight?> TryReadAsync(
        string projectId, Guid insightId, Guid workerId, string runId, DateTimeOffset nextPlannedTrigger,
        DateTimeOffset completionDeadline, CancellationToken cancellationToken, DateTimeOffset? plannedTrigger = null)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.ScheduledGovernance);
        if (insightId == Guid.Empty || string.IsNullOrWhiteSpace(projectId) || projectId.Trim() == ProjectContext.AllProjectIdsSentinel)
            throw new ArgumentException("One concrete project and Insight are required.");

        var project = ProjectContext.Normalize(projectId);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: false);
        var candidate = await dbContext.ConversationInsights.AsNoTracking()
            .Where(row => row.TenantId == actor.TenantId && row.OwnerUserId == actor.UserId && row.Id == insightId &&
                ProjectContext.Matches(row.ProjectId, project) &&
                (row.PromotionStatus == ConversationPromotionStatus.Pending || row.PromotionStatus == ConversationPromotionStatus.Failed ||
                    row.PromotionStatus == ConversationPromotionStatus.Deferred))
            .Select(row => new { row.Id, row.ProjectId, row.UpdatedAt, row.PromotionStatus })
            .SingleOrDefaultAsync(cancellationToken);
        if (candidate is null)
            return null;

        var owner = new ScheduledGovernanceClaimOwner(actor.TenantId!.Value, actor.UserId!.Value, workerId, runId);
        var resource = new ScheduledGovernanceClaimTarget(candidate.ProjectId, ScheduledGovernanceResourceKind.ConversationInsight, candidate.Id);
        var lease = await claims.TryAcquireAsync(owner, [resource], nextPlannedTrigger, completionDeadline,
            ScheduledGovernanceResourceClaimStore.DefaultLeaseDuration, cancellationToken, plannedTrigger);
        if (lease is null)
            return null;

        var handedOff = false;
        try
        {
            await using var guard = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            var transaction = (NpgsqlTransaction)guard.GetDbTransaction();
            if (!await claims.TryLockForWriteAsync(transaction, lease, cancellationToken))
                return null;

            var insight = await conversation.GetInsightAsync(candidate.Id, cancellationToken);
            if (insight is null || insight.UpdatedAt != candidate.UpdatedAt || insight.PromotionStatus != candidate.PromotionStatus ||
                !ProjectContext.Matches(insight.ProjectId, candidate.ProjectId) ||
                !await claims.TryLockForWriteAsync(transaction, lease, cancellationToken))
                return null;

            await guard.CommitAsync(cancellationToken);
            handedOff = true;
            return new(insight, lease);
        }
        finally
        {
            if (!handedOff)
                await ReleaseAsync(lease);
        }
    }

    internal async Task ReleaseAsync(ScheduledGovernanceResourceLease lease)
    {
        using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await claims.TryReleaseAsync(lease, releaseTimeout.Token);
        }
        catch (OperationCanceledException) when (releaseTimeout.IsCancellationRequested)
        {
            // The durable expiry permits another worker to take over.
        }
        catch (NpgsqlException)
        {
            // A temporarily unavailable database leaves the claim to expire.
        }
    }
}
