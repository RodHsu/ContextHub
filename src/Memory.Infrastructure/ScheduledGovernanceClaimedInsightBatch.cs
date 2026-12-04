using System.Diagnostics;
using Memory.Application;

namespace Memory.Infrastructure;

internal enum ScheduledGovernanceInsightBatchDisposition
{
    Pending,
    Applied,
    Replayed
}

internal sealed record ScheduledGovernanceInsightBatchItem(
    string ItemKey, ScheduledGovernanceInsightBatchDisposition Disposition, ScheduledGovernanceClaimReceipt? Receipt);

// Unsettled resources remain in the authoritative review source. This runner never
// advances the public batch cursor or records a terminal effect for a missed claim.
internal sealed class ScheduledGovernanceClaimedInsightBatch(
    ScheduledGovernanceDeferredInsightReview binding, ScheduledGovernanceClaimedInsightDispatch dispatch)
{
    internal async Task<IReadOnlyList<ScheduledGovernanceInsightBatchItem>> ExecuteAsync(
        GovernanceBatchExecuteRequest request, IReadOnlyList<GovernanceReviewItem> items,
        ScheduledGovernanceDispatchWindow window, Guid workerId, CancellationToken cancellationToken)
    {
        var results = new List<ScheduledGovernanceInsightBatchItem>(items.Count);
        var clock = Stopwatch.StartNew();
        var applied = 0;
        var hasBoundRequest = false;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reviewed = await binding.TryBindAsync(request, item, cancellationToken);
            if (reviewed is null)
            {
                results.Add(new(item.ItemKey, ScheduledGovernanceInsightBatchDisposition.Pending, null));
                continue;
            }

            if (!hasBoundRequest)
            {
                await dispatch.EnsureRequestIdentityAsync(reviewed, cancellationToken);
                hasBoundRequest = true;
            }

            var result = await ExecuteItemAsync(reviewed, item.ItemKey, window, workerId,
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
            return new(itemKey, ScheduledGovernanceInsightBatchDisposition.Pending, null);

        var prepared = await dispatch.TryPrepareAsync(reviewed, window, workerId,
            (_, _) => Task.FromResult<ConversationInsightSemanticEvidence?>(reviewed.Evidence), cancellationToken);
        if (prepared is null)
        {
            // A peer may have committed after the first receipt lookup.
            var settled = await dispatch.FindReceiptAsync(reviewed, workerId, cancellationToken);
            return settled is not null
                ? new(itemKey, ScheduledGovernanceInsightBatchDisposition.Replayed, settled)
                : new(itemKey, ScheduledGovernanceInsightBatchDisposition.Pending, null);
        }

        var completed = await dispatch.CompleteAsync(prepared, cancellationToken);
        return completed.Outcome switch
        {
            ConversationInsightSkipOutcome.Applied when completed.Receipt is not null =>
                new(itemKey, ScheduledGovernanceInsightBatchDisposition.Applied, completed.Receipt),
            ConversationInsightSkipOutcome.Replayed when completed.Receipt is not null =>
                new(itemKey, ScheduledGovernanceInsightBatchDisposition.Replayed, completed.Receipt),
            _ => new(itemKey, ScheduledGovernanceInsightBatchDisposition.Pending, null)
        };
    }
}
