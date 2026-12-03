using System.Diagnostics.Metrics;
using Memory.Application;

namespace Memory.Infrastructure;

internal static class ManagedStorageReconciliationMetrics
{
    internal const string MeterName = "ContextHub.ManagedStorage";
    private const string Presence = "presence";
    private const string Ciphertext = "ciphertext";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("contexthub.storage.reconciliation.attempts");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("contexthub.storage.reconciliation.attempt.duration", "ms");
    private static readonly Counter<long> Objects = Meter.CreateCounter<long>("contexthub.storage.reconciliation.completed.objects");
    private static readonly Counter<long> Chunks = Meter.CreateCounter<long>("contexthub.storage.reconciliation.completed.chunks");
    private static readonly Counter<long> Bytes = Meter.CreateCounter<long>("contexthub.storage.reconciliation.completed.bytes", "By");

    internal static void RecordPresence(ManagedObjectReconciliationResult? result, TimeSpan elapsed)
    {
        RecordAttempt(Presence, result is null ? "failed" : "succeeded", elapsed);
        if (result is null) return;

        Objects.Add(result.Checked, new("check", Presence), new("kind", "checked"));
        Objects.Add(result.Orphaned, new("check", Presence), new("kind", "orphaned"));
        Objects.Add(result.Missing, new("check", Presence), new("kind", "missing"));
    }

    internal static void RecordCiphertext(ManagedCiphertextAuditTickResult? result, TimeSpan elapsed)
    {
        var outcome = result?.Status switch
        {
            null => "failed",
            ManagedCiphertextAuditTickStatus.Progressed => "progressed",
            ManagedCiphertextAuditTickStatus.TimeBudgetReached => "time_budget_reached",
            ManagedCiphertextAuditTickStatus.StorageUnavailable => "storage_unavailable",
            ManagedCiphertextAuditTickStatus.LeaseLost => "lease_lost",
            ManagedCiphertextAuditTickStatus.PassFinished when result is { Totals: not null } => "pass_finished",
            _ => null
        };
        if (outcome is null) return;

        RecordAttempt(Ciphertext, outcome, elapsed);

        // Tick totals are cumulative. The service returns PassFinished only after saving the completion.
        if (result is not { Status: ManagedCiphertextAuditTickStatus.PassFinished, Totals: { } totals }) return;

        Chunks.Add(totals.VerifiedChunks, new("check", Ciphertext), new("kind", "verified"));
        Chunks.Add(totals.MissingChunks, new("check", Ciphertext), new("kind", "missing"));
        Chunks.Add(totals.IntegrityFailures, new("check", Ciphertext), new("kind", "integrity_failure"));
        Objects.Add(totals.InvalidManifests, new("check", Ciphertext), new("kind", "invalid_manifest"));
        Objects.Add(totals.DeferredObjects, new("check", Ciphertext), new("kind", "deferred"));
        Bytes.Add(totals.ObservedBytes, new KeyValuePair<string, object?>("check", Ciphertext));
    }

    private static void RecordAttempt(string check, string outcome, TimeSpan elapsed)
    {
        var checkTag = new KeyValuePair<string, object?>("check", check);
        var outcomeTag = new KeyValuePair<string, object?>("outcome", outcome);
        Attempts.Add(1, checkTag, outcomeTag);
        Duration.Record(elapsed.TotalMilliseconds, checkTag, outcomeTag);
    }
}
