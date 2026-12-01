namespace Memory.Domain;

public enum SkillCanonicalTagBindingOperation { Remove = 1, Restore = 2 }

public sealed class SkillCanonicalTagBindingReceipt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid ActorUserId { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public string ProjectKey { get; set; } = string.Empty;
    public Guid SkillId { get; set; }
    public Guid DefinitionId { get; set; }
    public Guid BindingId { get; set; }
    public string RequestId { get; set; } = string.Empty;
    public SkillCanonicalTagBindingOperation Operation { get; set; }
    public Guid? RestoresRemovalReceiptId { get; set; }
    public long PreviousDefinitionRevision { get; set; }
    public long DefinitionRevision { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}
