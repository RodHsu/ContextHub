using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.Application;

public enum ManagedCiphertextAuditTickStatus
{
    Idle,
    Progressed,
    PassFinished,
    StorageUnavailable,
    TimeBudgetReached,
    LeaseLost
}

public sealed record ManagedCiphertextAuditTickResult(
    ManagedCiphertextAuditTickStatus Status,
    ManagedCiphertextAuditTotals? Totals = null);

public interface IManagedCiphertextAuditService
{
    Task<ManagedCiphertextAuditTickResult> RunAsync(CancellationToken cancellationToken);
}

public static class ManagedCiphertextAuditRegistration
{
    public static IServiceCollection AddManagedCiphertextAudit(this IServiceCollection services)
    {
        services.AddScoped<ManagedCiphertextAuditReader>();
        services.AddScoped<IManagedCiphertextAuditService, ManagedCiphertextAuditService>();
        return services;
    }
}

internal sealed class ManagedCiphertextAuditService(
    ManagedCiphertextAuditReader reader,
    IManagedCiphertextAuditStateStore state,
    IClock clock) : IManagedCiphertextAuditService
{
    internal const int MaximumObjectsPerTick = 8;
    internal const int MaximumChunksPerTick = 16;
    internal const long MaximumReadBytesPerTick = 32L * 1024 * 1024;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PassInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan UnavailableDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ProgressDelay = TimeSpan.FromSeconds(15);

    public async Task<ManagedCiphertextAuditTickResult> RunAsync(CancellationToken cancellationToken)
    {
        var lease = await state.TryAcquireAsync(LeaseDuration, cancellationToken);
        if (lease is null) return new(ManagedCiphertextAuditTickStatus.Idle);

        using var deadline = new CancellationTokenSource(TimeBudget);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        var token = operation.Token;
        var progress = lease.Progress;
        var status = ManagedCiphertextAuditTickStatus.Progressed;
        try
        {
            progress ??= new(new(await reader.CaptureUpperObjectIdAsync(token)), new(), clock.UtcNow);
            var batch = new AuditBatch(progress);
            try
            {
                status = await ReadBatchAsync(batch, token);
            }
            finally
            {
                progress = batch.Progress;
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            status = ManagedCiphertextAuditTickStatus.TimeBudgetReached;
        }

        if (progress is null) return new(status);
        var passFinished = status == ManagedCiphertextAuditTickStatus.PassFinished;
        var nextDelay = status switch
        {
            ManagedCiphertextAuditTickStatus.PassFinished => PassInterval,
            ManagedCiphertextAuditTickStatus.StorageUnavailable => UnavailableDelay,
            _ => ProgressDelay
        };
        var saved = await state.SaveAsync(lease, passFinished ? null : progress,
            passFinished ? new(progress.Totals, progress.StartedAt) : null, nextDelay, cancellationToken);
        return saved ? new(status, progress.Totals) : new(ManagedCiphertextAuditTickStatus.LeaseLost);
    }

    private async Task<ManagedCiphertextAuditTickStatus> ReadBatchAsync(AuditBatch batch, CancellationToken cancellationToken)
    {
        if (batch.Progress.Position.UpperObjectId is not Guid upperObjectId)
            return ManagedCiphertextAuditTickStatus.PassFinished;

        ManagedCiphertextAuditObject? candidate = null;
        while (batch.Objects < MaximumObjectsPerTick && batch.Chunks < MaximumChunksPerTick)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var position = batch.Progress.Position;
            if (candidate is null)
            {
                batch.Objects++;
                if (position.CurrentObjectId is Guid currentId)
                {
                    candidate = await reader.ReadCurrentAsync(currentId, cancellationToken);
                    if (candidate is null || LayoutWitness(candidate) != position.LayoutWitness)
                    {
                        batch.Defer(currentId);
                        candidate = null;
                        continue;
                    }
                }
                else
                {
                    candidate = await reader.ReadNextAsync(upperObjectId, position.AfterObjectId, cancellationToken);
                    if (candidate is null) return ManagedCiphertextAuditTickStatus.PassFinished;
                    position = position with { CurrentObjectId = candidate.Id, LayoutWitness = LayoutWitness(candidate) };
                    batch.Move(position);
                }
            }

            if (!ManagedCiphertextAuditReader.TryGetExpectedLength(candidate, position.NextChunkIndex, out var length))
            {
                batch.Count(new(ManagedCiphertextCheckOutcome.ManifestInvalid));
                batch.AdvancePast(candidate.Id);
                candidate = null;
                continue;
            }

            // The current provider checks at most one extra byte to spot oversized content.
            var readBudget = (long)length + 1;
            if (batch.BudgetedBytes + readBudget > MaximumReadBytesPerTick) break;
            batch.BudgetedBytes += readBudget;
            batch.Chunks++;
            var result = await reader.VerifyChunkAsync(candidate, position.NextChunkIndex, cancellationToken);
            if (result.Outcome == ManagedCiphertextCheckOutcome.StorageUnavailable)
                return ManagedCiphertextAuditTickStatus.StorageUnavailable;
            if (result.Outcome == ManagedCiphertextCheckOutcome.Changed)
            {
                batch.Defer(candidate.Id);
                candidate = null;
                continue;
            }

            batch.Count(result);
            var nextChunkIndex = position.NextChunkIndex + 1;
            if (nextChunkIndex < candidate.ChunkCount)
            {
                batch.Move(position with { NextChunkIndex = nextChunkIndex });
                continue;
            }

            batch.AdvancePast(candidate.Id);
            candidate = null;
        }

        return ManagedCiphertextAuditTickStatus.Progressed;
    }

    private static string LayoutWitness(ManagedCiphertextAuditObject candidate)
    {
        var layout = FormattableString.Invariant(
            $"{candidate.Id:D}:{candidate.TenantId:D}:{candidate.OwnerUserId:D}:{candidate.StorageId}:{candidate.Generation}:{candidate.PlaintextLength}:{candidate.ChunkSize}:{candidate.ChunkCount}:{candidate.ProjectId}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(layout)));
    }

    private sealed class AuditBatch(ManagedCiphertextAuditProgress progress)
    {
        public ManagedCiphertextAuditProgress Progress { get; private set; } = progress;
        public int Objects { get; set; }
        public int Chunks { get; set; }
        public long BudgetedBytes { get; set; }

        public void Move(ManagedCiphertextAuditPosition position) => Progress = Progress with { Position = position };

        public void AdvancePast(Guid id)
            => Move(new(Progress.Position.UpperObjectId, AfterObjectId: id));

        public void Defer(Guid id)
        {
            Progress = Progress with { Totals = Progress.Totals with { DeferredObjects = Progress.Totals.DeferredObjects + 1 } };
            AdvancePast(id);
        }

        public void Count(ManagedCiphertextCheck result)
        {
            var totals = Progress.Totals;
            totals = result.Outcome switch
            {
                ManagedCiphertextCheckOutcome.Verified => totals with { VerifiedChunks = totals.VerifiedChunks + 1 },
                ManagedCiphertextCheckOutcome.Missing => totals with { MissingChunks = totals.MissingChunks + 1 },
                ManagedCiphertextCheckOutcome.IntegrityFailure => totals with { IntegrityFailures = totals.IntegrityFailures + 1 },
                ManagedCiphertextCheckOutcome.ManifestInvalid => totals with { InvalidManifests = totals.InvalidManifests + 1 },
                _ => throw new InvalidOperationException("The audit outcome cannot advance the cursor.")
            };
            Progress = Progress with { Totals = totals with { ObservedBytes = totals.ObservedBytes + result.ObservedBytes } };
        }
    }
}
