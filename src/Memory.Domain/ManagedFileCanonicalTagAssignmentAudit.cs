namespace Memory.Domain;

public sealed class ManagedFileCanonicalTagAssignmentAudit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid ActorUserId { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public string ProjectKey { get; set; } = string.Empty;
    public Guid FileId { get; set; }
    public Guid FileVersionId { get; set; }
    public long ClassificationRevision { get; set; }
    public Guid DefinitionId { get; set; }
    public Guid BindingId { get; set; }
    public string RequestId { get; set; } = string.Empty;
    public long PreviousDefinitionRevision { get; set; }
    public long DefinitionRevision { get; set; }
    public DateTimeOffset AssignedAt { get; set; }
}
