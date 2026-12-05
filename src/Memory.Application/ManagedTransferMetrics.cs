using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memory.Application;

internal static class ManagedTransferMetrics
{
    internal const string MeterName = "ContextHub.ManagedStorage.Transfer";
    internal const string InstrumentPrefix = "contexthub.storage.transfer.";

    internal static async Task<TResult> MeasureAsync<TResult>(
        string operation,
        IApplicationDbContext dbContext,
        Func<Task<TResult>> transfer,
        Func<TResult, (string Outcome, long Bytes)> summarize)
    {
        var started = Stopwatch.GetTimestamp();
        var ownsTransaction = CanCountCommittedBytes(dbContext);
        var outcome = "failed";
        long bytes = 0;
        try
        {
            var result = await transfer();
            (outcome, bytes) = summarize(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        catch (Exception error) when (error is TimeoutException or DbException { InnerException: TimeoutException })
        {
            outcome = "timeout";
            throw;
        }
        finally
        {
            Record(operation, outcome, started, ownsTransaction ? bytes : 0);
        }
    }

    private static bool CanCountCommittedBytes(IApplicationDbContext dbContext)
    {
        try
        {
            // A returned result cannot establish that a caller-owned transaction committed.
            return dbContext.CurrentTransactionIsolationLevel is null && System.Transactions.Transaction.Current is null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void Record(string operation, string outcome, long started, long bytes)
    {
        try
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var operationTag = new KeyValuePair<string, object?>("operation", operation);
            var outcomeTag = new KeyValuePair<string, object?>("outcome", outcome);
            Instruments.Attempts.Add(1, operationTag, outcomeTag);
            Instruments.Duration.Record(elapsed, operationTag, outcomeTag);
            if (bytes > 0)
                Instruments.CommittedBytes.Add(bytes, operationTag);
        }
        catch (Exception)
        {
            // A telemetry consumer must not change the transfer result.
        }
    }

    private static class Instruments
    {
        private static readonly Meter Meter = new(MeterName);
        internal static readonly Counter<long> Attempts = Meter.CreateCounter<long>(InstrumentPrefix + "attempts");
        internal static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(InstrumentPrefix + "attempt.duration", "ms");
        internal static readonly Counter<long> CommittedBytes = Meter.CreateCounter<long>(InstrumentPrefix + "committed.bytes", "By");

        // Keep publication inside Record's error boundary.
        static Instruments() { }
    }
}
