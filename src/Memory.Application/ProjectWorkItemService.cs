using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Memory.Domain;

namespace Memory.Application;

public sealed class ProjectWorkItemService(
    IApplicationDbContext dbContext,
    IRequestActorAccessor actorAccessor,
    IClock clock,
    Func<IWorkItemEditingService>? editing = null) : IProjectWorkItemService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ProjectWorkItemResult> CreateAsync(ProjectWorkItemCreateRequest request, CancellationToken cancellationToken)
    {
        var projectId = ProjectContext.Normalize(request.ProjectId);
        ValidateText(request.Title, 200, "Work item title");
        ValidateOptionalText(request.Description, 12000, "Work item description");
        var tags = NormalizeTags(request.Tags);
        var checklist = NormalizeChecklist(request.ChecklistItems);
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: true);
        if (ProjectContext.IsShared(projectId) || ProjectContext.IsUser(projectId))
        {
            throw new InvalidOperationException("Project work items require a regular ProjectId.");
        }

        var now = clock.UtcNow;
        if (!Enum.IsDefined(request.DefinitionState) || request.DefinitionState == ProjectWorkItemDefinitionState.InDevelopment)
            throw new InvalidOperationException("Unsupported definition state for creation on this version.");

        var entity = new ProjectWorkItem
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = projectId,
            Title = request.Title.Trim(),
            Description = request.Description?.Trim() ?? string.Empty,
            Tags = tags,
            DefinitionState = request.DefinitionState,
            Priority = Math.Clamp(request.Priority, 0, 100),
            DueAt = request.DueAt,
            CreatedAt = now,
            UpdatedAt = now
        };
        entity.ChecklistItems = checklist.Select((content, index) => new ProjectWorkItemChecklistItem
        {
            WorkItemId = entity.Id,
            Content = content,
            SortOrder = index,
            CreatedAt = now,
            UpdatedAt = now
        }).ToArray();
        await dbContext.ProjectWorkItems.AddAsync(entity, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return Map(entity);
    }

    public Task<ProjectWorkItemResult> UpdateAsync(ProjectWorkItemUpdateRequest request, CancellationToken cancellationToken)
    {
        var hasFlat = request.Title is not null || request.Description is not null || request.Tags is not null ||
            request.Status.HasValue || request.Priority.HasValue || request.DueAt.HasValue || request.DefinitionState.HasValue;
        if (request.Edit is not null && hasFlat) throw new ArgumentException("Use either a typed edit patch or legacy update fields, not both.");
        var patch = request.Edit ?? new WorkItemEditPatch(request.Title, request.Description, request.Tags, request.Priority,
            request.Status, request.DefinitionState, request.DueAt.HasValue ? new(EditDueAtMode.Set, request.DueAt) : new());
        return ApplyVersionedAsync(request.Id, request.ExpectedRevision, request.RequestId, request.Operation, patch, cancellationToken);
    }

    public Task<ProjectWorkItemResult?> GetAsync(Guid workItemId, bool includeArchived, CancellationToken cancellationToken)
        => ReadAsync(workItemId, includeArchived, null, cancellationToken);

    public Task<ProjectWorkItemResult?> GetInProjectAsync(string projectId, Guid workItemId, bool includeArchived, CancellationToken cancellationToken)
        => ReadAsync(workItemId, includeArchived, projectId?.Trim() ?? string.Empty, cancellationToken);

    private async Task<ProjectWorkItemResult?> ReadAsync(Guid workItemId, bool includeArchived, string? projectId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        if (projectId is not null &&
            (projectId.Length == 0 || ProjectContext.IsShared(projectId) || ProjectContext.IsUser(projectId) ||
             projectId == ProjectContext.AllProjectIdsSentinel || !CanReadProject(actor, projectId)))
        {
            return null;
        }
        var query = ApplyActorScope(dbContext.ProjectWorkItems.AsNoTracking().Include(x => x.ChecklistItems), actor);
        if (projectId is not null)
        {
            query = query.Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, projectId));
        }
        if (!includeArchived) query = query.Where(x => x.ArchivedAt == null);
        var entity = await query.SingleOrDefaultAsync(x => x.Id == workItemId, cancellationToken);
        if (entity is null || (projectId is null && !CanReadProject(actor, entity.ProjectId))) return null;
        return Map(entity);
    }

    private static bool CanReadProject(ContextHubRequestActor actor, string projectId)
    {
        try
        {
            ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: false);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // An ID-based read must not disclose an inaccessible item's existence or project.
            return false;
        }
    }

    public async Task<IReadOnlyList<ProjectWorkItemResult>> ListAsync(ProjectWorkItemListRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        var projectId = ProjectContext.Normalize(request.ProjectId);
        ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: false);
        var query = ApplyActorScope(dbContext.ProjectWorkItems.AsNoTracking().Include(x => x.ChecklistItems), actor).Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, projectId));
        if (!request.IncludeArchived) query = query.Where(x => x.ArchivedAt == null);
        if (request.Status.HasValue) query = query.Where(x => x.Status == request.Status.Value);
        if (request.DefinitionState.HasValue) query = query.Where(x => x.DefinitionState == request.DefinitionState.Value);
        var term = request.Query?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(term))
        {
            query = query.Where(item => item.Title.ToLower().Contains(term) || item.Description.ToLower().Contains(term) ||
                item.Tags.Any(tag => tag.ToLower().Contains(term)));
        }

        var items = await query.OrderBy(x => x.Status == ProjectWorkItemStatus.Completed || x.Status == ProjectWorkItemStatus.Cancelled)
            .ThenByDescending(x => x.Priority).ThenBy(x => x.DueAt).ThenByDescending(x => x.UpdatedAt).ThenBy(x => x.Id)
            .Skip(Math.Max(0, request.Offset))
            .Take(Math.Clamp(request.Limit, 1, 200)).ToListAsync(cancellationToken);
        return items.Select(Map).ToArray();
    }

    public Task<ProjectWorkItemResult> SetArchivedAsync(ProjectWorkItemArchiveRequest request, CancellationToken cancellationToken)
        => ApplyVersionedAsync(request.WorkItemId, request.ExpectedRevision, request.RequestId,
            request.Archived ? WorkItemEditOperation.Archive : WorkItemEditOperation.Restore, new(), cancellationToken);

    public Task<ProjectWorkItemResult> SetChecklistItemCompletionAsync(ProjectWorkItemChecklistUpdateRequest request, CancellationToken cancellationToken)
        => ApplyVersionedAsync(request.WorkItemId, request.ExpectedRevision, request.RequestId, WorkItemEditOperation.ChecklistComplete,
            new(ChecklistItemId: request.ChecklistItemId, IsCompleted: request.IsCompleted), cancellationToken);

    public Task<ProjectWorkItemResult> SetGovernanceExclusionAsync(ProjectWorkItemGovernanceExclusionRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.GovernanceTrackerManage);
        if (!actor.IsAdmin) throw new UnauthorizedAccessException("Governance tracker management is unavailable.");
        if (string.IsNullOrWhiteSpace(request.ProjectId)) throw new ArgumentException("An explicit ProjectId is required.");
        return ApplyVersionedAsync(request.WorkItemId, request.ExpectedRevision, request.RequestId,
            WorkItemEditOperation.GovernanceExclusion, new(GovernanceExclusion: new(request.GovernanceRunId, request.Reason, request.Excluded)),
            cancellationToken, request.ProjectId);
    }

    private async Task<ProjectWorkItemResult> ApplyVersionedAsync(Guid workItemId, long? expectedRevision, string? requestId,
        WorkItemEditOperation operation, WorkItemEditPatch patch, CancellationToken cancellationToken, string? expectedProject = null)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        if (expectedProject is not null)
        {
            expectedProject = ProjectContext.Normalize(expectedProject);
            try { ActorAuthorization.EnsureProjectAllowed(actor, expectedProject, write: true); }
            catch (UnauthorizedAccessException) { throw new KeyNotFoundException("Work item is unavailable."); }
        }

        // Resolve only authorized scope, never an original-version precondition on behalf of a caller.
        var project = await VersionedTargetProjects(dbContext.ProjectWorkItems.AsNoTracking(), actor, workItemId, expectedProject)
            .SingleOrDefaultAsync(cancellationToken) ?? throw new KeyNotFoundException("Work item is unavailable.");
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        var command = WorkItemEditContract.Normalize(new(project, workItemId, expectedRevision, requestId ?? string.Empty, operation, patch));
        var service = editing?.Invoke() ?? throw new NotSupportedException("Versioned work item editing is not configured.");
        var receipt = await service.ApplyAsync(command, cancellationToken);
        return receipt.Result with { EditReceipt = WorkItemEditReceiptMetadata.From(receipt) };
    }

    internal static IQueryable<string> VersionedTargetProjects(IQueryable<ProjectWorkItem> items,
        ContextHubRequestActor actor, Guid workItemId, string? expectedProject)
    {
        var targets = ApplyActorScope(items, actor).Where(item => item.Id == workItemId);
        if (actor.HasUser && actor.AllowedProjectIds.Count > 0)
        {
            var projects = ProjectContext.IdentityKeys(actor.AllowedProjectIds);
            targets = targets.Where(item => projects.Contains(ProjectContext.IdentityKey(item.ProjectId)) ||
                ProjectContext.Matches(item.ProjectId, ProjectContext.SharedProjectId) ||
                ProjectContext.Matches(item.ProjectId, ProjectContext.UserProjectId));
        }
        var denied = ProjectContext.IdentityKeys((actor.DeniedReadProjectIds ?? []).Concat(actor.DeniedWriteProjectIds ?? []));
        if (denied.Length > 0)
            targets = targets.Where(item => !denied.Contains(ProjectContext.IdentityKey(item.ProjectId)));
        if (expectedProject is not null)
            targets = targets.Where(item => ProjectContext.Matches(item.ProjectId, expectedProject));
        return targets.Select(item => item.ProjectId);
    }

    internal static IQueryable<ProjectWorkItem> ApplyActorScope(IQueryable<ProjectWorkItem> query, ContextHubRequestActor actor)
        => !actor.HasUser ? query : actor.IsServiceActor
            ? query.Where(x => x.TenantId == actor.TenantId)
            : query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId);
    private static ProjectWorkItemResult Map(ProjectWorkItem x) => new(x.Id, x.ProjectId, x.Title, x.Description, x.Tags, x.ChecklistItems.OrderBy(item => item.SortOrder).Select(item => new ProjectWorkItemChecklistItemResult(item.Id, item.Content, item.IsCompleted, item.SortOrder)).ToArray(), x.Status, x.Priority, x.DueAt, x.CreatedAt, x.UpdatedAt, x.CompletedAt, x.ArchivedAt)
    {
        Revision = x.Revision,
        DefinitionState = x.DefinitionState,
        GovernanceExclusions = ReadExclusions(x.GovernanceExclusionsJson)
    };

    private static string[] NormalizeTags(IReadOnlyList<string>? tags)
        => (tags ?? []).Select(tag => tag.Trim()).Where(tag => tag.Length is > 0 and <= 50).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
    private static string[] NormalizeChecklist(IReadOnlyList<string>? items)
    {
        var result = (items ?? []).Select(item => item.Trim()).Where(item => item.Length > 0).Take(100).ToArray();
        if (result.Any(item => item.Length > 500)) throw new InvalidOperationException("Checklist item must not exceed 500 characters.");
        return result;
    }
    private static void ValidateText(string value, int max, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > max) throw new InvalidOperationException($"{field} is required and must not exceed {max} characters.");
    }
    private static void ValidateOptionalText(string? value, int max, string field)
    {
        if (value is not null && value.Trim().Length > max) throw new InvalidOperationException($"{field} must not exceed {max} characters.");
    }

    private static IReadOnlyList<ProjectWorkItemGovernanceExclusionResult> ReadExclusions(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ProjectWorkItemGovernanceExclusionResult[]>(json, JsonOptions) ?? [];
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Persisted work item governance exclusions are invalid.", exception);
        }
    }

}
