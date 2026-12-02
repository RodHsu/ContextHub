namespace Memory.Domain;

public sealed class CanonicalTagMergeReceipt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid ActorUserId { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public string ProjectKey { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public Guid SourceId { get; set; }
    public Guid TargetId { get; set; }
    public long SourceRevision { get; set; }
    public long TargetRevision { get; set; }
    public string ImpactSha256 { get; set; } = string.Empty;
    public int AffectedBindings { get; set; }
    public int ConflictingBindings { get; set; }
    public DateTimeOffset AppliedAt { get; set; }
}
