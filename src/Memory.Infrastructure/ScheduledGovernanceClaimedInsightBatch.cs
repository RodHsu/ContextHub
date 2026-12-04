using System.Diagnostics;
using Memory.Application;

namespace Memory.Infrastructure;

internal enum ScheduledGovernanceInsightBatchDisposition
{
    Pending,
    Applied,
    Replayed,
    AlreadyApplied,
    NoChange
}

internal sealed record ScheduledGovernanceInsightBatchItem(
    string ItemKey, ScheduledGovernanceInsightBatchDisposition Disposition, ScheduledGovernanceClaimReceipt? Receipt);

// Stage the admitted batch before attempting effects. The pending ledger holds
// metadata for re-review and does not authorize any later claim or mutation.
internal sealed class ScheduledGovernanceClaimedInsightBatch(
    ScheduledGovernanceDeferredInsightReview binding, ScheduledGovernanceClaimedInsightDispatch dispatch)
{
    internal async Task<IReadOnlyList<ScheduledGovernanceInsightBatchItem>> ExecuteAsync(
        GovernanceBatchExecuteRequest request, IReadOnlyList<GovernanceReviewItem> items,
        ScheduledGovernanceDispatchWindow window, Guid workerId, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var bound = new List<(GovernanceReviewItem Item, ScheduledGovernanceReviewedInsight? Review)>(items.Count);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bound.Add((item, await binding.TryBindAsync(request, item, cancellationToken)));
        }

        await dispatch.StageReviewedBatchAsync(bound.Select(candidate => candidate.Review)
            .OfType<ScheduledGovernanceReviewedInsight>().ToArray(), cancellationToken);

        var results = new List<ScheduledGovernanceInsightBatchItem>(items.Count);
        var applied = 0;
        foreach (var (item, review) in bound)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScheduledGovernanceInsightBatchItem result = review is null
                ? new(item.ItemKey, ScheduledGovernanceInsightBatchDisposition.Pending, null)
                : await ExecuteItemAsync(review, item.ItemKey, window, workerId,
                    applied < request.MaxMutations && clock.Elapsed < TimeSpan.FromSeconds(request.MaxDurationSeconds),
                    cancellationToken);
            if (result.Disposition == ScheduledGovernanceInsightBatchDisposition.Applied)
                applied++;
            results.Add(result);
        }

        return results;
    }

    private async Task<ScheduledGovernanceInsightBatchItem> ExecuteItemAsync(
        ScheduledGovernanceReviewedInsight reviewed, string itemKey, ScheduledGovernanceDispatchWindow window,
        Guid workerId, bool mayClaim, CancellationToken cancellationToken)
    {
        var prior = await dispatch.FindReceiptAsync(reviewed, workerId, cancellationToken);
        if (prior is not null)
            return new(itemKey, ScheduledGovernanceInsightBatchDisposition.Replayed, prior);

        if (!mayClaim)
            return await ReconcileAsync(reviewed, itemKey, workerId, cancellationToken);

        var prepared = await dispatch.TryPrepareAsync(reviewed, window, workerId,
            (_, _) => Task.FromResult<ConversationInsightSemanticEvidence?>(reviewed.Evidence), cancellationToken);
        if (prepared is null)
        {
            // A peer may have committed after the first receipt lookup.
            var settled = await dispatch.FindReceiptAsync(reviewed, workerId, cancellationToken);
            return settled is not null
                ? new(itemKey, ScheduledGovernanceInsightBatchDisposition.Replayed, settled)
                : await ReconcileAsync(reviewed, itemKey, workerId, cancellationToken);
        }

        var completed = await dispatch.CompleteAsync(prepared, cancellationToken);
        return completed.Outcome switch
        {
            ConversationInsightSkipOutcome.Applied when completed.Receipt is not null =>
                new(itemKey, ScheduledGovernanceInsightBatchDisposition.Applied, completed.Receipt),
            ConversationInsightSkipOutcome.Replayed when completed.Receipt is not null =>
                new(itemKey, ScheduledGovernanceInsightBatchDisposition.Replayed, completed.Receipt),
            _ => await ReconcileAsync(reviewed, itemKey, workerId, cancellationToken)
        };
    }

    private async Task<ScheduledGovernanceInsightBatchItem> ReconcileAsync(
        ScheduledGovernanceReviewedInsight review, string itemKey, Guid workerId, CancellationToken cancellationToken)
    {
        if (await dispatch.WasAppliedByAnotherRunAsync(review, workerId, cancellationToken))
            return new(itemKey, ScheduledGovernanceInsightBatchDisposition.AlreadyApplied, null);
        if (await dispatch.WasResolvedManuallyAsync(review, cancellationToken))
            return new(itemKey, ScheduledGovernanceInsightBatchDisposition.NoChange, null);
        return new(itemKey, ScheduledGovernanceInsightBatchDisposition.Pending, null);
    }
}
