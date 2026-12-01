using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed record SkillCanonicalTagBindingRequest(
    Guid SkillId, string ProjectId, Guid DefinitionId, Guid BindingId, long ExpectedDefinitionRevision,
    string RequestId, SkillCanonicalTagBindingOperation Operation, Guid? ExpectedRemovalReceiptId = null);

public sealed record SkillCanonicalTagBindingOperationResult(
    Guid ReceiptId, Guid SkillId, string ProjectId, Guid DefinitionId, Guid BindingId, string RequestId,
    SkillCanonicalTagBindingOperation Operation, Guid? RestoresRemovalReceiptId, long PreviousDefinitionRevision,
    long DefinitionRevision, DateTimeOffset ChangedAt, bool Replayed = false);

public sealed record RestorableSkillCanonicalTag(
    Guid DefinitionId, Guid BindingId, string Name, long DefinitionRevision, Guid RemovalReceiptId, DateTimeOffset RemovedAt);

public sealed record RestorableSkillCanonicalTags(
    Guid SkillId, string ProjectId, int Offset, bool HasMore, IReadOnlyList<RestorableSkillCanonicalTag> Items);

public interface ISkillCanonicalTagBindingService
{
    Task<SkillCanonicalTagBindingOperationResult> ApplyAsync(SkillCanonicalTagBindingRequest request, CancellationToken cancellationToken);
    Task<RestorableSkillCanonicalTags> ListRestorableAsync(Guid skillId, string? projectId, int offset, int limit, CancellationToken cancellationToken);
}

public sealed class SkillCanonicalTagBindingService(
    IApplicationDbContext dbContext, IRequestActorAccessor actorAccessor, IClock clock) : ISkillCanonicalTagBindingService
{
    public async Task<SkillCanonicalTagBindingOperationResult> ApplyAsync(SkillCanonicalTagBindingRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var project = SkillCanonicalTagAssignmentService.ValidateProject(request.ProjectId);
        var isRestore = request.Operation == SkillCanonicalTagBindingOperation.Restore;
        if (request.SkillId == Guid.Empty || request.DefinitionId == Guid.Empty || request.BindingId == Guid.Empty ||
            request.ExpectedDefinitionRevision <= 0 || !SkillCanonicalTagAssignmentService.IsValidRequestId(request.RequestId) ||
            !Enum.IsDefined(request.Operation) || isRestore != request.ExpectedRemovalReceiptId.HasValue ||
            request.ExpectedRemovalReceiptId == Guid.Empty)
            throw new ArgumentException("The Skill tag binding operation requires an exact scoped intent.");

        var (tenantId, ownerId) = RequireOwner(project);
        var projectKey = ProjectContext.IdentityKey(project);
        var resourceId = request.SkillId.ToString("D");
        try
        {
            return await dbContext.ExecuteInTransactionAsync(async ct =>
            {
                await CanonicalTagMutationAuthority.LockAsync(dbContext, tenantId, project, ct);
                if (!await dbContext.LockOwnedActiveSkillAsync(tenantId, ownerId, request.SkillId, ct))
                    throw Unavailable();

                var definition = await dbContext.CanonicalTagDefinitions.SingleOrDefaultAsync(row =>
                    row.Id == request.DefinitionId && row.TenantId == tenantId && row.OwnerUserId == ownerId &&
                    ProjectContext.Matches(row.ProjectId, project), ct) ?? throw Unavailable();
                var binding = await dbContext.CanonicalTagBindings.SingleOrDefaultAsync(row =>
                    row.Id == request.BindingId && row.TenantId == tenantId && row.OwnerUserId == ownerId &&
                    row.DefinitionId == definition.Id && ProjectContext.Matches(row.ProjectId, project) &&
                    row.ResourceType == "Skill" && row.ResourceId == resourceId, ct) ?? throw Unavailable();
                var receipts = ScopedReceipts(tenantId, ownerId, projectKey);
                var original = await receipts.SingleOrDefaultAsync(row => row.RequestId == request.RequestId, ct);
                if (original is not null)
                {
                    if (original.SkillId != request.SkillId || original.DefinitionId != request.DefinitionId ||
                        original.BindingId != request.BindingId || original.Operation != request.Operation ||
                        original.RestoresRemovalReceiptId != request.ExpectedRemovalReceiptId ||
                        original.PreviousDefinitionRevision != request.ExpectedDefinitionRevision)
                        throw new SkillCanonicalTagAssignmentConflictException(SkillCanonicalTagAssignmentConflicts.RequestIdentityMismatch);

                    return ToResult(original, replayed: true);
                }

                if (definition.Revision != request.ExpectedDefinitionRevision)
                    throw new SkillCanonicalTagAssignmentConflictException(
                        SkillCanonicalTagAssignmentConflicts.StaleDefinitionRevision, definition.Revision);
                if (definition.Status != CanonicalTagStatus.Active)
                    throw new SkillCanonicalTagAssignmentConflictException(SkillCanonicalTagAssignmentConflicts.InactiveDefinition);
                if (definition.Revision == long.MaxValue)
                    throw new SkillCanonicalTagAssignmentConflictException(SkillCanonicalTagAssignmentConflicts.DefinitionRevisionLimit);
                if (binding.Status != (isRestore ? "Removed" : "Active"))
                    throw new SkillCanonicalTagAssignmentConflictException("BindingStateConflict");
                if (isRestore)
                {
                    var latest = await receipts.Where(row => row.BindingId == binding.Id && row.SkillId == request.SkillId &&
                            row.DefinitionId == definition.Id)
                        .OrderByDescending(row => row.DefinitionRevision).FirstOrDefaultAsync(ct);
                    if (latest is null || latest.Operation != SkillCanonicalTagBindingOperation.Remove ||
                        latest.Id != request.ExpectedRemovalReceiptId)
                        throw new SkillCanonicalTagAssignmentConflictException("RemovalReceiptMismatch");
                }

                var now = clock.UtcNow;
                now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
                var receipt = new SkillCanonicalTagBindingReceipt
                {
                    TenantId = tenantId,
                    ActorUserId = ownerId,
                    ProjectId = definition.ProjectId,
                    ProjectKey = projectKey,
                    SkillId = request.SkillId,
                    DefinitionId = definition.Id,
                    BindingId = binding.Id,
                    RequestId = request.RequestId,
                    Operation = request.Operation,
                    RestoresRemovalReceiptId = request.ExpectedRemovalReceiptId,
                    PreviousDefinitionRevision = definition.Revision,
                    DefinitionRevision = definition.Revision + 1,
                    ChangedAt = now
                };
                binding.Status = isRestore ? "Active" : "Removed";
                binding.LastValidatedAt = now;
                definition.Revision = receipt.DefinitionRevision;
                definition.UpdatedAt = now;
                dbContext.SkillCanonicalTagBindingReceipts.Add(receipt);
                await dbContext.SaveChangesAsync(ct);
                return ToResult(receipt, replayed: false);
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new SkillCanonicalTagAssignmentConflictException(SkillCanonicalTagAssignmentConflicts.StaleDefinitionRevision);
        }
    }

    public async Task<RestorableSkillCanonicalTags> ListRestorableAsync(
        Guid skillId, string? projectId, int offset, int limit, CancellationToken cancellationToken)
    {
        var project = SkillCanonicalTagAssignmentService.ValidateProject(projectId);
        if (skillId == Guid.Empty || offset is < 0 or > 10_000 || limit is < 1 or > 50)
            throw new ArgumentException("The restorable Skill tag query is invalid.");
        var (tenantId, ownerId) = RequireOwner(project);
        var ownedSkill = dbContext.Skills.AsNoTracking().Where(row =>
            row.Id == skillId && row.TenantId == tenantId && row.OwnerUserId == ownerId && row.ArchivedAt == null);
        if (!await ownedSkill.AnyAsync(cancellationToken))
            throw Unavailable();

        var receipts = ScopedReceipts(tenantId, ownerId, ProjectContext.IdentityKey(project)).Where(row => row.SkillId == skillId);
        var resourceId = skillId.ToString("D");
        var query = from removal in receipts
                    join binding in dbContext.CanonicalTagBindings.AsNoTracking() on removal.BindingId equals binding.Id
                    join definition in dbContext.CanonicalTagDefinitions.AsNoTracking() on removal.DefinitionId equals definition.Id
                    where removal.Operation == SkillCanonicalTagBindingOperation.Remove && binding.DefinitionId == definition.Id &&
                          binding.TenantId == tenantId && binding.OwnerUserId == ownerId && definition.TenantId == tenantId &&
                          definition.OwnerUserId == ownerId && ProjectContext.Matches(binding.ProjectId, project) &&
                          ProjectContext.Matches(definition.ProjectId, project) && binding.ResourceType == "Skill" &&
                          binding.ResourceId == resourceId && binding.Status == "Removed" &&
                          definition.Status == CanonicalTagStatus.Active && definition.Revision > 0 && definition.Revision < long.MaxValue &&
                          !receipts.Any(row => row.BindingId == binding.Id && row.DefinitionRevision > removal.DefinitionRevision) &&
                          ownedSkill.Any()
                    orderby definition.NormalizedName, binding.Id
                    select new RestorableSkillCanonicalTag(definition.Id, binding.Id, definition.CanonicalName,
                        definition.Revision, removal.Id, removal.ChangedAt);
        var rows = await query.Skip(offset).Take(limit + 1).ToArrayAsync(cancellationToken);
        return new(skillId, project, offset, rows.Length > limit, rows.Take(limit).ToArray());
    }

    private (Guid TenantId, Guid OwnerId) RequireOwner(string project)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAuthenticatedUser(actor);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.SkillsManage);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        return (actor.TenantId!.Value, actor.UserId!.Value);
    }

    private IQueryable<SkillCanonicalTagBindingReceipt> ScopedReceipts(Guid tenantId, Guid actorId, string projectKey)
        => dbContext.SkillCanonicalTagBindingReceipts.AsNoTracking()
            .Where(row => row.TenantId == tenantId && row.ActorUserId == actorId && row.ProjectKey == projectKey);

    private static KeyNotFoundException Unavailable() => new("The Skill tag binding target is not available.");

    private static SkillCanonicalTagBindingOperationResult ToResult(SkillCanonicalTagBindingReceipt row, bool replayed)
        => new(row.Id, row.SkillId, row.ProjectId, row.DefinitionId, row.BindingId, row.RequestId, row.Operation,
            row.RestoresRemovalReceiptId, row.PreviousDefinitionRevision, row.DefinitionRevision, row.ChangedAt, replayed);
}
