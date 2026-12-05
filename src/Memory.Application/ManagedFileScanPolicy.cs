using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Memory.Application;

public sealed class ManagedFileScanPolicyOptions
{
    public const string SectionName = "ManagedFileScanPolicy";
    public bool Enabled { get; set; }
    public string ScannerSetVersion { get; set; } = string.Empty;
    public string SecurityPolicyVersion { get; set; } = string.Empty;
    public int BatchSize { get; set; } = 64;

    public bool IsValid()
        => !Enabled || (IsVersion(ScannerSetVersion) && IsVersion(SecurityPolicyVersion) && BatchSize is >= 1 and <= 256);

    private static bool IsVersion(string value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 100 && value == value.Trim() && !value.Any(char.IsControl);
}

public sealed record ManagedFileScanPolicyCursor(Guid UpperBound, Guid After);

public sealed record ManagedFileScanPolicyBatchResult(int Marked, ManagedFileScanPolicyCursor? Continuation);

public sealed class ManagedFileScanPolicyReconciler(
    IApplicationDbContext dbContext,
    IClock clock,
    IOptions<ManagedFileScanPolicyOptions> options)
{
    public const string AuditPurpose = "scan-policy-drift";
    public const string AuditReason = "CurrentAssessmentRequired";

    public async Task<int> RunAsync(CancellationToken cancellationToken)
        => (await RunBatchAsync(null, cancellationToken)).Marked;

    public async Task<ManagedFileScanPolicyBatchResult> RunBatchAsync(
        ManagedFileScanPolicyCursor? cursor, CancellationToken cancellationToken)
    {
        var policy = options.Value;
        if (!policy.Enabled) return new(0, null);
        if (!policy.IsValid()) throw new InvalidOperationException("The managed file scan policy is incomplete.");

        var stale = dbContext.FileVersions.Where(version =>
            version.Lifecycle == FileVersionLifecycle.Ready && !version.NeedsRescan &&
            version.Classification != FileClassification.Quarantined &&
            version.FileAsset!.State != FileAssetState.LogicalDeleted &&
            (version.ScannerSetVersion != policy.ScannerSetVersion || version.SecurityPolicyVersion != policy.SecurityPolicyVersion));
        var staleIds = stale.Select(version => version.Id);
        var upper = cursor?.UpperBound ??
            await staleIds.OrderByDescending(id => id).Select(id => (Guid?)id).FirstOrDefaultAsync(cancellationToken);
        if (upper is not Guid upperBound) return new(0, null);

        var candidates = staleIds.Where(id => id.CompareTo(upperBound) <= 0);
        if (cursor is not null)
        {
            var after = cursor.After;
            candidates = candidates.Where(id => id.CompareTo(after) > 0);
        }

        var candidateLimit = 2 * policy.BatchSize;
        var page = await candidates.OrderBy(id => id).Take(candidateLimit).ToArrayAsync(cancellationToken);
        var marked = 0;
        var examined = 0;
        while (examined < page.Length && marked < policy.BatchSize)
        {
            marked += await MarkAsync(page[examined]);
            examined++;
        }

        if (examined == 0) return new(0, null);
        var lastExamined = page[examined - 1];
        var reachedEnd = lastExamined == upperBound || (examined == page.Length && page.Length < candidateLimit);
        return new(marked, reachedEnd ? null : new(upperBound, lastExamined));

        Task<int> MarkAsync(Guid id)
            => dbContext.ExecuteInTransactionAsync(async ct =>
            {
                if (!await dbContext.TryAcquireTransactionLockAsync($"file-security:{id}", ct)) return 0;
                var version = await stale.Include(item => item.FileAsset).AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct);
                if (version is null) return 0;

                var now = clock.UtcNow;
                var changed = await stale.Where(item => item.Id == id && item.ClassificationRevision == version.ClassificationRevision)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(item => item.Lifecycle, FileVersionLifecycle.NeedsRescan)
                        .SetProperty(item => item.NeedsRescan, true)
                        .SetProperty(item => item.ClassificationRevision, item => item.ClassificationRevision + 1)
                        .SetProperty(item => item.SearchProjectionAllowed, false)
                        .SetProperty(item => item.EmbeddingAllowed, false)
                        .SetProperty(item => item.UpdatedAt, now), ct);
                if (changed == 0) return 0;

                await dbContext.FileRepresentations.Where(item => item.FileVersionId == id && item.InvalidatedAt == null)
                    .ExecuteUpdateAsync(update => update.SetProperty(item => item.InvalidatedAt, now), ct);
                await dbContext.FileSearchProjections.Where(item => item.FileVersionId == id)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(item => item.Classification, version.Classification)
                        .SetProperty(item => item.ClassificationRevision, version.ClassificationRevision + 1)
                        .SetProperty(item => item.ContentSearchEnabled, false)
                        .SetProperty(item => item.EmbeddingEnabled, false)
                        .SetProperty(item => item.RedactedText, string.Empty)
                        .SetProperty(item => item.InvalidatedAt, item => item.InvalidatedAt ?? now)
                        .SetProperty(item => item.UpdatedAt, now), ct);

                dbContext.FileAccessEvents.Add(new FileAccessEvent
                {
                    FileAssetId = version.FileAssetId,
                    FileVersionId = id,
                    TenantId = version.FileAsset!.TenantId,
                    OwnerUserId = version.FileAsset.OwnerUserId,
                    ProjectId = version.FileAsset.ProjectId ?? string.Empty,
                    ActorId = "system:managed-file-scan-policy",
                    Operation = FileOperation.SecurityRescan,
                    Purpose = AuditPurpose,
                    Allowed = true,
                    ReasonCode = AuditReason,
                    CreatedAt = now
                });
                await dbContext.SaveChangesAsync(ct);
                return 1;
            }, cancellationToken);
    }
}
