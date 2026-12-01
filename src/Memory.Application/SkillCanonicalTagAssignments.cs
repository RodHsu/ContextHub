using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed record SkillCanonicalTagAssignmentRequest(
    Guid SkillId, string ProjectId, Guid DefinitionId, long ExpectedDefinitionRevision, string RequestId);

public sealed record SkillCanonicalTagAssignmentReceipt(
    Guid ReceiptId, Guid SkillId, string ProjectId, Guid DefinitionId, Guid BindingId, string RequestId,
    long PreviousDefinitionRevision, long DefinitionRevision, DateTimeOffset AssignedAt, bool Replayed = false);

public sealed record SkillCanonicalTagCandidate(Guid DefinitionId, string Name, long DefinitionRevision);

public sealed record SkillCanonicalTagCandidatesResult(
    Guid SkillId, string ProjectId, int Offset, bool HasMore, IReadOnlyList<SkillCanonicalTagCandidate> Items);

public static class SkillCanonicalTagAssignmentConflicts
{
    public const string StaleDefinitionRevision = nameof(StaleDefinitionRevision);
    public const string InactiveDefinition = nameof(InactiveDefinition);
    public const string DefinitionRevisionLimit = nameof(DefinitionRevisionLimit);
    public const string AlreadyAssigned = nameof(AlreadyAssigned);
    public const string HistoricalBinding = nameof(HistoricalBinding);
    public const string RequestIdentityMismatch = nameof(RequestIdentityMismatch);
}

public sealed class SkillCanonicalTagAssignmentConflictException(string code, long? definitionRevision = null) : Exception(code)
{
    public string Code { get; } = code;
    public long? DefinitionRevision { get; } = definitionRevision;
}

public interface ISkillCanonicalTagAssignmentService
{
    Task<SkillCanonicalTagCandidatesResult> ListCandidatesAsync(Guid skillId, string? projectId, string? search, int offset, int limit, CancellationToken cancellationToken);
    Task<SkillCanonicalTagAssignmentReceipt> AssignAsync(SkillCanonicalTagAssignmentRequest request, CancellationToken cancellationToken);
}

internal static class CanonicalTagMutationAuthority
{
    public static Task LockAsync(IApplicationDbContext dbContext, Guid tenantId, string projectId, CancellationToken cancellationToken)
        => dbContext.AcquireTransactionLockAsync($"canonical-tag-mutation:{tenantId:N}:{ProjectContext.IdentityKey(projectId)}", cancellationToken);
}

public sealed class SkillCanonicalTagAssignmentService(
    IApplicationDbContext dbContext, IRequestActorAccessor actorAccessor, IClock clock) : ISkillCanonicalTagAssignmentService
{
    public async Task<SkillCanonicalTagCandidatesResult> ListCandidatesAsync(
        Guid skillId, string? projectId, string? search, int offset, int limit, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAuthenticatedUser(actor);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.SkillsManage);
        var project = ValidateProject(projectId);
        var searchText = search?.Trim() ?? string.Empty;
        if (skillId == Guid.Empty || searchText.Length > 100 || searchText.Any(char.IsControl) ||
            offset is < 0 or > 10_000 || limit is < 1 or > 50)
            throw new ArgumentException("A valid scoped Skill canonical tag candidate query is required.");

        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        var tenantId = actor.TenantId!.Value;
        var ownerId = actor.UserId!.Value;
        var ownedSkill = dbContext.Skills.AsNoTracking().Where(skill =>
            skill.Id == skillId && skill.TenantId == tenantId && skill.OwnerUserId == ownerId && skill.ArchivedAt == null);
        if (!await ownedSkill.AnyAsync(cancellationToken))
            throw Unavailable();

        var resourceId = skillId.ToString("D");
        var boundDefinitionIds = dbContext.CanonicalTagBindings.AsNoTracking().Where(binding =>
            binding.TenantId == tenantId && binding.OwnerUserId == ownerId &&
            ProjectContext.Matches(binding.ProjectId, project) && binding.ResourceType == "Skill" && binding.ResourceId == resourceId)
            .Select(binding => binding.DefinitionId);
        var definitions = dbContext.CanonicalTagDefinitions.AsNoTracking().Where(definition =>
            definition.TenantId == tenantId && definition.OwnerUserId == ownerId &&
            ProjectContext.Matches(definition.ProjectId, project) && definition.Status == CanonicalTagStatus.Active &&
            definition.Revision > 0 && definition.Revision < long.MaxValue && !boundDefinitionIds.Contains(definition.Id) && ownedSkill.Any());
        if (searchText.Length > 0)
        {
            var prefix = CanonicalTagResolver.NormalizeTag(searchText);
            if (prefix.Length == 0)
                return new(skillId, project, offset, false, []);

            definitions = definitions.Where(definition => definition.NormalizedName.StartsWith(prefix));
        }

        var rows = await definitions.OrderBy(definition => definition.NormalizedName).ThenBy(definition => definition.Id)
            .Skip(offset).Take(limit + 1)
            .Select(definition => new SkillCanonicalTagCandidate(definition.Id, definition.CanonicalName, definition.Revision))
            .ToArrayAsync(cancellationToken);
        return new(skillId, project, offset, rows.Length > limit, rows.Take(limit).ToArray());
    }

    public async Task<SkillCanonicalTagAssignmentReceipt> AssignAsync(SkillCanonicalTagAssignmentRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.SkillsManage);
        var project = Validate(request);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        var tenantId = actor.TenantId!.Value;
        var ownerId = actor.UserId!.Value;
        var projectKey = ProjectContext.IdentityKey(project);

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

                var original = await dbContext.SkillCanonicalTagAssignmentAudits.AsNoTracking().SingleOrDefaultAsync(row =>
                    row.TenantId == tenantId && row.ActorUserId == ownerId && row.ProjectKey == projectKey &&
                    row.RequestId == request.RequestId, ct);
                if (original is not null)
                {
                    if (original.SkillId != request.SkillId || original.DefinitionId != request.DefinitionId ||
                        original.PreviousDefinitionRevision != request.ExpectedDefinitionRevision)
                        throw new SkillCanonicalTagAssignmentConflictException(SkillCanonicalTagAssignmentConflicts.RequestIdentityMismatch);

                    return ToReceipt(original, replayed: true);
                }

                if (definition.Revision != request.ExpectedDefinitionRevision)
                    throw new SkillCanonicalTagAssignmentConflictException(
                        SkillCanonicalTagAssignmentConflicts.StaleDefinitionRevision, definition.Revision);
                if (definition.Status != CanonicalTagStatus.Active)
                    throw new SkillCanonicalTagAssignmentConflictException(SkillCanonicalTagAssignmentConflicts.InactiveDefinition);
                if (definition.Revision == long.MaxValue)
                    throw new SkillCanonicalTagAssignmentConflictException(SkillCanonicalTagAssignmentConflicts.DefinitionRevisionLimit);

                var resourceId = request.SkillId.ToString("D");
                var existingStatus = await dbContext.CanonicalTagBindings.AsNoTracking().Where(row =>
                    row.TenantId == tenantId && row.OwnerUserId == ownerId && row.DefinitionId == definition.Id &&
                    ProjectContext.Matches(row.ProjectId, project) && row.ResourceType == "Skill" && row.ResourceId == resourceId)
                    .Select(row => row.Status).SingleOrDefaultAsync(ct);
                if (existingStatus is not null)
                    throw new SkillCanonicalTagAssignmentConflictException(existingStatus == "Active"
                        ? SkillCanonicalTagAssignmentConflicts.AlreadyAssigned : SkillCanonicalTagAssignmentConflicts.HistoricalBinding);

                var now = clock.UtcNow;
                now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
                var binding = new CanonicalTagBinding
                {
                    TenantId = tenantId,
                    OwnerUserId = ownerId,
                    DefinitionId = definition.Id,
                    ProjectId = definition.ProjectId,
                    ResourceType = "Skill",
                    ResourceId = resourceId,
                    Source = "Manual",
                    Confidence = 1m,
                    Status = "Active",
                    CreatedAt = now,
                    LastValidatedAt = now
                };
                var audit = new SkillCanonicalTagAssignmentAudit
                {
                    TenantId = tenantId,
                    ActorUserId = ownerId,
                    ProjectId = definition.ProjectId,
                    ProjectKey = projectKey,
                    SkillId = request.SkillId,
                    DefinitionId = definition.Id,
                    BindingId = binding.Id,
                    RequestId = request.RequestId,
                    PreviousDefinitionRevision = definition.Revision,
                    DefinitionRevision = definition.Revision + 1,
                    AssignedAt = now
                };
                binding.EvidenceRef = $"skill-tag-assignment:{audit.Id:D}";

                // Bump the existing concurrency token so a retained writer's stale merge/lifecycle update cannot commit.
                definition.Revision = audit.DefinitionRevision;
                definition.UpdatedAt = now;
                dbContext.CanonicalTagBindings.Add(binding);
                dbContext.SkillCanonicalTagAssignmentAudits.Add(audit);
                await dbContext.SaveChangesAsync(ct);
                return ToReceipt(audit, replayed: false);
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new SkillCanonicalTagAssignmentConflictException(SkillCanonicalTagAssignmentConflicts.StaleDefinitionRevision);
        }
    }

    private static string Validate(SkillCanonicalTagAssignmentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var project = ValidateProject(request.ProjectId);
        if (request.SkillId == Guid.Empty || request.DefinitionId == Guid.Empty ||
            request.ExpectedDefinitionRevision <= 0 || !IsValidRequestId(request.RequestId))
            throw new ArgumentException("A valid scoped Skill canonical tag assignment is required.");

        return project;
    }

    internal static bool IsValidRequestId(string? requestId)
        => requestId is { Length: >= 1 and <= 128 } &&
           requestId.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    internal static string ValidateProject(string? projectId)
    {
        var project = projectId?.Trim();
        if (string.IsNullOrEmpty(project) || project.Length > 200 || project.Any(char.IsControl) ||
            project == ProjectContext.AllProjectIdsSentinel || ProjectContext.IsShared(project) || ProjectContext.IsUser(project) ||
            ProjectContext.Matches(project, ProjectContext.DefaultProjectId))
            throw new ArgumentException("An explicit writable project is required for Skill canonical tags.");

        return project;
    }

    private static KeyNotFoundException Unavailable() => new("The Skill canonical tag target is not available.");

    private static SkillCanonicalTagAssignmentReceipt ToReceipt(SkillCanonicalTagAssignmentAudit audit, bool replayed)
        => new(audit.Id, audit.SkillId, audit.ProjectId, audit.DefinitionId, audit.BindingId, audit.RequestId,
            audit.PreviousDefinitionRevision, audit.DefinitionRevision, audit.AssignedAt, replayed);
}
