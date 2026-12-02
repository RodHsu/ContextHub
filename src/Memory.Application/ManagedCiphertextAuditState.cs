namespace Memory.Application;

public sealed record ManagedCiphertextAuditPosition(
    Guid? UpperObjectId,
    Guid? AfterObjectId = null,
    Guid? CurrentObjectId = null,
    int NextChunkIndex = 0,
    string? LayoutWitness = null);

public sealed record ManagedCiphertextAuditTotals(
    long VerifiedChunks = 0,
    long MissingChunks = 0,
    long IntegrityFailures = 0,
    long InvalidManifests = 0,
    long DeferredObjects = 0,
    long ObservedBytes = 0);

public sealed record ManagedCiphertextAuditProgress(
    ManagedCiphertextAuditPosition Position,
    ManagedCiphertextAuditTotals Totals,
    DateTimeOffset StartedAt);

public sealed record ManagedCiphertextAuditCompletion(
    ManagedCiphertextAuditTotals Totals,
    DateTimeOffset StartedAt);

public sealed record ManagedCiphertextAuditLease(
    Guid Token,
    ManagedCiphertextAuditProgress? Progress);

public interface IManagedCiphertextAuditStateStore
{
    Task<ManagedCiphertextAuditLease?> TryAcquireAsync(TimeSpan leaseDuration, CancellationToken cancellationToken);

    Task<bool> SaveAsync(
        ManagedCiphertextAuditLease lease,
        ManagedCiphertextAuditProgress? progress,
        ManagedCiphertextAuditCompletion? completion,
        TimeSpan nextDelay,
        CancellationToken cancellationToken);
}
