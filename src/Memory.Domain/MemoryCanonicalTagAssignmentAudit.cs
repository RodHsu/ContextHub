namespace Memory.Domain;

public sealed class MemoryCanonicalTagAssignmentAudit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid ActorUserId { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public string ProjectKey { get; set; } = string.Empty;
    public string ResourceType { get; set; } = string.Empty;
    public Guid TargetId { get; set; }
    public int TargetVersion { get; set; }
    public Guid DefinitionId { get; set; }
    public Guid BindingId { get; set; }
    public string RequestId { get; set; } = string.Empty;
    public long PreviousDefinitionRevision { get; set; }
    public long DefinitionRevision { get; set; }
    public DateTimeOffset AssignedAt { get; set; }
}
