namespace Memory.Domain;

public enum ManagedObjectReclaimKind
{
    FilePrimary = 1,
    StagedExpiry
}

public sealed class ManagedObjectReclaimClaim
{
    public Guid ManagedObjectId { get; init; }
    public Guid ClaimId { get; init; }
    public ManagedObjectReclaimKind Kind { get; init; }
    public int EncryptionGeneration { get; init; }
    public Guid? AttemptId { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
}
