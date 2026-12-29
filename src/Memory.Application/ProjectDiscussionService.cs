using System.Data;
using Microsoft.EntityFrameworkCore;
using Memory.Domain;

namespace Memory.Application;

public sealed class ProjectDiscussionService(
    IApplicationDbContext dbContext,
    IClock clock,
    IRequestActorAccessor actorAccessor) : IProjectDiscussionService
{
    public async Task<ProjectHierarchyResult> SetChildrenAsync(ProjectHierarchySetChildrenRequest request, CancellationToken cancellationToken)
    {
        var parent = ProjectContext.Normalize(request.ParentProjectId);
        var children = NormalizeProjects(request.ChildProjectIds).Where(x => !ProjectContext.Matches(x, parent)).ToArray();
        EnsureRegularProjects([parent, .. children], minimumCount: 1);
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureProjectAllowed(actor, parent, write: true);
        ActorAuthorization.EnsureProjectsAllowed(actor, children, write: false);
        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await dbContext.AcquireTransactionLockAsync(PlatformFoundationStore.AuthorizationWriteLockKey, cancellationToken);
        var existing = await ApplyActorScope(dbContext.ProjectHierarchies.Where(x =>
                x.Dimension == "discussion" && Memory.Application.ProjectContext.Matches(x.ParentProjectId, parent)), actor)
            .ToArrayAsync(cancellationToken);
        var inheritableChildren = existing.Where(edge => edge.AuthorizationInheritable)
            .Select(edge => edge.ChildProjectId).ToHashSet(ProjectContext.IdentityComparer);
        dbContext.ProjectHierarchies.RemoveRange(existing.Where(edge => !edge.AuthorizationInheritable));
        var now = clock.UtcNow;
        foreach (var child in children.Where(child => !inheritableChildren.Contains(child)))
        {
            await dbContext.ProjectHierarchies.AddAsync(new ProjectHierarchy { TenantId = actor.TenantId, OwnerUserId = actor.UserId, ParentProjectId = parent, ChildProjectId = child, Dimension = "discussion", AuthorizationInheritable = false, Revision = 1, CreatedAt = now, UpdatedAt = now }, cancellationToken);
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ProjectHierarchyResult(parent, children, now);
    }

    public async Task<ProjectHierarchyResult> GetChildrenAsync(string parentProjectId, CancellationToken cancellationToken)
    {
        var parent = ProjectContext.Normalize(parentProjectId);
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureProjectAllowed(actor, parent, write: false);
        var children = await ApplyActorScope(dbContext.ProjectHierarchies.AsNoTracking().Where(x => x.Dimension == "discussion" && Memory.Application.ProjectContext.Matches(x.ParentProjectId, parent)), actor).OrderBy(x => x.ChildProjectId).ToListAsync(cancellationToken);
        return new ProjectHierarchyResult(parent, children.Select(x => x.ChildProjectId).ToArray(), children.Select(x => x.UpdatedAt).DefaultIfEmpty(DateTimeOffset.MinValue).Max());
    }

    public async Task<DiscussionThreadDetailResult> CreateThreadAsync(DiscussionThreadCreateRequest request, CancellationToken cancellationToken)
    {
        var host = ProjectContext.Normalize(request.HostProjectId);
        var sender = ProjectContext.Normalize(request.SenderProjectId);
        var participants = NormalizeProjects([.. request.ParticipantProjectIds, host, sender]);
        EnsureRegularProjects(participants);
        ValidateText(request.Title, 200, "Discussion title");
        ValidateText(request.InitialMessage, 12000, "Initial message");
        EnsureActorCanReadParticipants(participants);
        ActorAuthorization.EnsureProjectAllowed(actorAccessor.Current, sender, write: true);
        var now = clock.UtcNow;
        var actor = actorAccessor.Current;
        var thread = new DiscussionThread { TenantId = actor.TenantId, OwnerUserId = actor.UserId, HostProjectId = host, Title = request.Title.Trim(), CreatedAt = now, UpdatedAt = now };
        thread.Participants.AddRange(participants.Select(x => new DiscussionParticipant { ThreadId = thread.Id, ProjectId = x, LastReadAt = ProjectContext.Matches(x, sender) ? now : DateTimeOffset.MinValue }));
        thread.Messages.Add(new DiscussionMessage { ThreadId = thread.Id, SenderProjectId = sender, Content = request.InitialMessage.Trim(), CreatedAt = now });
        await dbContext.DiscussionThreads.AddAsync(thread, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return MapDetail(thread, sender);
    }

    public async Task<IReadOnlyList<DiscussionThreadResult>> ListThreadsAsync(DiscussionThreadListRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        var project = string.IsNullOrWhiteSpace(request.ProjectId) ? null : ProjectContext.Normalize(request.ProjectId);
        if (project is not null) ActorAuthorization.EnsureProjectAllowed(actor, project, write: false);
        IQueryable<DiscussionThread> query = dbContext.DiscussionThreads.AsNoTracking();
        query = ApplyActorScope(query, actor);
        if (!request.IncludeArchived) query = query.Where(x => x.ArchivedAt == null);
        if (project is not null) query = query.Where(x => x.Participants.Any(p => Memory.Application.ProjectContext.Matches(p.ProjectId, project)));
        else if (actor.AllowedProjectIds.Count > 0) query = query.Where(x => x.Participants.Any(p => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(p.ProjectId))));
        if (!string.IsNullOrWhiteSpace(request.HostProjectId)) { var host = ProjectContext.Normalize(request.HostProjectId); ActorAuthorization.EnsureProjectAllowed(actor, host, false); query = query.Where(x => Memory.Application.ProjectContext.Matches(x.HostProjectId, host)); }
        if (!string.IsNullOrWhiteSpace(request.Status)) query = query.Where(x => x.Status == request.Status.Trim());
        // Notification polling needs participant IDs and a count, never message bodies.
        return await query.OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id)
            .Skip(Math.Max(0, request.Offset)).Take(Math.Clamp(request.Limit, 1, 100))
            .Select(t => new DiscussionThreadResult(t.Id, t.HostProjectId, t.Title, t.Status,
                t.Participants.OrderBy(p => p.ProjectId).Select(p => p.ProjectId).ToArray(),
                project == null ? 0 : t.Messages.Count(m => !ProjectContext.Matches(m.SenderProjectId, project)
                    && t.Participants.Any(p => ProjectContext.Matches(p.ProjectId, project) && p.LastReadAt < m.CreatedAt)),
                t.CreatedAt, t.UpdatedAt, t.ArchivedAt))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<DiscussionThreadDetailResult?> GetThreadAsync(Guid threadId, string? readerProjectId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        if (!string.IsNullOrWhiteSpace(readerProjectId))
            ActorAuthorization.EnsureProjectAllowed(actor, ProjectContext.Normalize(readerProjectId), write: false);

        var thread = await LoadThreadAsync(threadId, cancellationToken);
        if (thread is null) return null;

        string reader;
        try { reader = ResolveReaderProjectId(thread, readerProjectId); }
        catch (UnauthorizedAccessException) { return null; }
        return MapDetail(thread, reader);
    }

    public async Task<DiscussionThreadDetailResult?> GetPageAsync(Guid threadId, string? readerProjectId, DiscussionPageRequest page, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        if (!string.IsNullOrWhiteSpace(readerProjectId))
            ActorAuthorization.EnsureProjectAllowed(actor, ProjectContext.Normalize(readerProjectId), write: false);

        if (page.Limit is < 1 or > 50 || new[] { page.BeforeMessageId, page.AfterMessageId, page.MessageId }.Count(id => id.HasValue) > 1)
            throw new ArgumentException("Use a limit of 1–50 and at most one beforeMessageId, afterMessageId or messageId.");

        var thread = await ApplyActorScope(dbContext.DiscussionThreads.AsNoTracking(), actor)
            .Include(t => t.Participants).SingleOrDefaultAsync(t => t.Id == threadId, cancellationToken);
        if (thread is null) return null;
        string reader;
        try { reader = ResolveReaderProjectId(thread, readerProjectId); }
        catch (UnauthorizedAccessException) { return null; }

        var all = dbContext.DiscussionMessages.AsNoTracking().Where(m => m.ThreadId == threadId);
        var query = all;
        var forward = page.AfterMessageId.HasValue;
        if ((page.BeforeMessageId ?? page.AfterMessageId ?? page.MessageId) is Guid id)
        {
            var anchor = await all.Where(m => m.Id == id).Select(m => new { m.CreatedAt }).SingleOrDefaultAsync(cancellationToken);
            if (anchor is null) return null;
            query = page.MessageId.HasValue ? all.Where(m => m.Id == id)
                : forward ? all.Where(m => m.CreatedAt > anchor.CreatedAt || (m.CreatedAt == anchor.CreatedAt && m.Id.CompareTo(id) > 0))
                : all.Where(m => m.CreatedAt < anchor.CreatedAt || (m.CreatedAt == anchor.CreatedAt && m.Id.CompareTo(id) < 0));
        }

        var ordered = forward ? query.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            : query.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id);
        // Always return one whole message, even if escaping it exceeds the normal page budget.
        var remaining = 16384;
        await foreach (var message in ordered.Take(page.Limit).AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            remaining -= message.Content.Length;
            if (remaining < 0 && thread.Messages.Count > 0) break;
            thread.Messages.Add(message);
        }

        var result = MapDetail(thread, reader);
        if (result.Messages.Count == 0)
            return result with { HasOlder = forward, HasNewer = page.BeforeMessageId.HasValue };
        var first = result.Messages[0];
        var last = result.Messages[^1];
        return result with
        {
            HasOlder = await all.AnyAsync(m => m.CreatedAt < first.CreatedAt || (m.CreatedAt == first.CreatedAt && m.Id.CompareTo(first.Id) < 0), cancellationToken),
            HasNewer = await all.AnyAsync(m => m.CreatedAt > last.CreatedAt || (m.CreatedAt == last.CreatedAt && m.Id.CompareTo(last.Id) > 0), cancellationToken)
        };
    }

    public async Task<DiscussionThreadResult?> CloseThreadAsync(Guid threadId, CancellationToken cancellationToken)
    {
        var thread = await LoadThreadAsync(threadId, cancellationToken);
        if (thread is null) return null;

        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureProjectAllowed(actor, thread.HostProjectId, write: true);
        EnsureNotArchived(thread);

        if (string.Equals(thread.Status, "Open", StringComparison.OrdinalIgnoreCase))
        {
            thread.Status = "Closed";
            thread.UpdatedAt = clock.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return MapSummary(thread, thread.HostProjectId);
    }

    public async Task<DiscussionThreadResult?> SetThreadArchivedAsync(Guid threadId, bool archived, CancellationToken cancellationToken)
    {
        var thread = await LoadThreadAsync(threadId, cancellationToken);
        if (thread is null) return null;

        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureProjectAllowed(actor, thread.HostProjectId, write: true);

        var shouldChange = archived ? thread.ArchivedAt is null : thread.ArchivedAt is not null;
        if (shouldChange)
        {
            var now = clock.UtcNow;
            thread.ArchivedAt = archived ? now : null;
            thread.UpdatedAt = now;
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return MapSummary(thread, thread.HostProjectId);
    }

    public async Task<DiscussionThreadResult?> AdvanceThreadReadCursorAsync(Guid threadId, string? readerProjectId, Guid lastReadMessageId, CancellationToken cancellationToken)
    {
        var thread = await ApplyActorScope(dbContext.DiscussionThreads.AsNoTracking(), actorAccessor.Current)
            .Include(t => t.Participants).SingleOrDefaultAsync(t => t.Id == threadId, cancellationToken);
        if (thread is null) return null;
        EnsureNotArchived(thread);
        var reader = ResolveReaderProjectId(thread, readerProjectId);
        var participant = thread.Participants.Single(p => ProjectContext.Matches(p.ProjectId, reader));
        var messages = dbContext.DiscussionMessages.Where(m => m.ThreadId == threadId);
        var timestamp = await messages.Where(m => m.Id == lastReadMessageId).Select(m => (DateTimeOffset?)m.CreatedAt)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ArgumentException("The read cursor message does not belong to this discussion thread.", nameof(lastReadMessageId));
        // A legacy timestamp cursor cannot acknowledge part of a tied group.
        if (timestamp > participant.LastReadAt && await messages.AnyAsync(m =>
            m.CreatedAt == timestamp && m.Id.CompareTo(lastReadMessageId) > 0, cancellationToken))
            throw new ArgumentException("Acknowledge only the last message at this timestamp.", nameof(lastReadMessageId));

        var target = dbContext.DiscussionParticipants.Where(p => p.ThreadId == threadId && p.ProjectId == participant.ProjectId);
        var affected = await target.Where(p => p.LastReadAt < timestamp && p.Thread!.ArchivedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.LastReadAt, timestamp), cancellationToken);
        var state = await target.Select(p => new { p.LastReadAt, p.Thread!.ArchivedAt }).SingleAsync(cancellationToken);
        if (affected == 0)
        {
            // Only a still-active participant already at or past this message is an idempotent replay.
            if (state.ArchivedAt.HasValue)
                throw new InvalidOperationException("Discussion thread is archived. Restore it before making changes.");
            if (state.LastReadAt < timestamp)
                throw new InvalidOperationException("The read cursor was not advanced. Reload the discussion before retrying.");
        }
        var cursor = state.LastReadAt;
        var unread = await messages.CountAsync(m => m.CreatedAt > cursor && !ProjectContext.Matches(m.SenderProjectId, reader), cancellationToken);
        return MapSummary(thread, reader) with { UnreadCount = unread };
    }

    public async Task<DiscussionMessageResult> AddMessageAsync(DiscussionMessageCreateRequest request, CancellationToken cancellationToken)
    {
        ValidateText(request.Content, 12000, "Discussion message");
        ActorAuthorization.EnsureScopeAllowed(actorAccessor.Current, SecurityScopes.MemoryWrite);
        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // Serialize appends until commit so a later insert cannot land behind an issued cursor.
        await dbContext.AcquireTransactionLockAsync($"discussion-append:{request.ThreadId:D}", cancellationToken);
        var thread = await ApplyActorScope(dbContext.DiscussionThreads.AsNoTracking(), actorAccessor.Current)
            .Include(t => t.Participants).SingleOrDefaultAsync(t => t.Id == request.ThreadId, cancellationToken)
            ?? throw new InvalidOperationException("Discussion thread was not found.");
        EnsureNotArchived(thread);
        if (!string.Equals(thread.Status, "Open", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Discussion thread is closed.");
        var sender = ProjectContext.Normalize(request.SenderProjectId);
        _ = ResolveReaderProjectId(thread, sender);
        ActorAuthorization.EnsureProjectAllowed(actorAccessor.Current, sender, write: true);
        var previous = await dbContext.DiscussionMessages.Where(m => m.ThreadId == thread.Id)
            .MaxAsync(m => (DateTimeOffset?)m.CreatedAt, cancellationToken);
        // PostgreSQL persists microseconds, including when two writers observe the same clock tick.
        var now = clock.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        if (previous.HasValue && now <= previous.Value)
            now = previous.Value.AddMicroseconds(1);
        var message = new DiscussionMessage { ThreadId = thread.Id, SenderProjectId = sender, Content = request.Content.Trim(), CreatedAt = now };
        await dbContext.DiscussionMessages.AddAsync(message, cancellationToken);
        // Sending does not acknowledge skipped replies. Own messages are already excluded from unread counts.
        await dbContext.SaveChangesAsync(cancellationToken);
        var updated = await dbContext.DiscussionThreads
            .Where(x => x.Id == thread.Id && x.Status == "Open" && x.ArchivedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UpdatedAt, now), cancellationToken);
        if (updated != 1) throw new InvalidOperationException("Discussion thread is no longer open.");
        await transaction.CommitAsync(cancellationToken);
        return new DiscussionMessageResult(message.Id, sender, message.Content, now);
    }

    private async Task<DiscussionThread?> LoadThreadAsync(Guid id, CancellationToken cancellationToken)
        => await ApplyActorScope(dbContext.DiscussionThreads.Include(x => x.Participants).Include(x => x.Messages).Where(x => x.Id == id), actorAccessor.Current).SingleOrDefaultAsync(cancellationToken);
    private string ResolveReaderProjectId(DiscussionThread thread, string? readerProjectId)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        if (!string.IsNullOrWhiteSpace(readerProjectId))
        {
            var requested = ProjectContext.Normalize(readerProjectId);
            ActorAuthorization.EnsureProjectAllowed(actor, requested, false);
            if (!thread.Participants.Any(x => Memory.Application.ProjectContext.Matches(x.ProjectId, requested))) throw new UnauthorizedAccessException($"Project '{requested}' is not a discussion participant.");
            return requested;
        }

        var readable = thread.Participants.Select(x => x.ProjectId)
            .FirstOrDefault(project => ActorAuthorization.IsProjectAllowed(actor, project, write: false));
        return readable ?? throw new UnauthorizedAccessException("No readable discussion participant is available for the current token.");
    }
    private void EnsureActorCanReadParticipants(IReadOnlyList<string> projects) { var actor = actorAccessor.Current; ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead); ActorAuthorization.EnsureProjectsAllowed(actor, projects, false); }
    private static IQueryable<DiscussionThread> ApplyActorScope(IQueryable<DiscussionThread> query, ContextHubRequestActor actor)
    {
        if (!actor.HasUser) return query;
        var visible = actor.IsServiceActor
            ? query.Where(x => x.TenantId == actor.TenantId)
            : query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId);
        if (actor.DeniedReadProjectIds is { Count: > 0 } deniedProjects)
        {
            var denied = ProjectContext.IdentityKeys(deniedProjects);
            visible = visible.Where(thread => !thread.Participants.Any(participant =>
                denied.Contains(ProjectContext.IdentityKey(participant.ProjectId))));
        }
        return visible;
    }

    private static IQueryable<ProjectHierarchy> ApplyActorScope(IQueryable<ProjectHierarchy> query, ContextHubRequestActor actor)
        => !actor.HasUser
            ? query
            : actor.IsServiceActor
                ? query.Where(x => x.TenantId == actor.TenantId)
                : query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId);
    private static string[] NormalizeProjects(IReadOnlyList<string> projects) => projects.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => ProjectContext.Normalize(x)).Distinct(ProjectContext.IdentityComparer).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    private static void EnsureRegularProjects(IReadOnlyList<string> projects, int minimumCount = 2) { if (projects.Count < minimumCount || projects.Any(x => ProjectContext.IsShared(x) || ProjectContext.IsUser(x))) throw new InvalidOperationException("Discussions require at least two regular ProjectIds; project hierarchy requires regular ProjectIds."); }
    private static void ValidateText(string value, int maxLength, string field) { if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > maxLength) throw new InvalidOperationException($"{field} is required and must not exceed {maxLength} characters."); }
    private static DiscussionThreadResult MapSummary(DiscussionThread thread, string? reader)
    {
        var participant = reader is null
            ? null
            : thread.Participants.SingleOrDefault(p => Memory.Application.ProjectContext.Matches(p.ProjectId, reader));
        var unreadCount = participant is null
            ? 0
            : thread.Messages.Count(x => x.CreatedAt > participant.LastReadAt && !Memory.Application.ProjectContext.Matches(x.SenderProjectId, reader));
        return new(thread.Id, thread.HostProjectId, thread.Title, thread.Status, thread.Participants.Select(x => x.ProjectId).OrderBy(x => x).ToArray(), unreadCount, thread.CreatedAt, thread.UpdatedAt, thread.ArchivedAt);
    }
    private static DiscussionThreadDetailResult MapDetail(DiscussionThread thread, string reader)
    {
        var participant = thread.Participants.Single(x => Memory.Application.ProjectContext.Matches(x.ProjectId, reader));
        var messages = thread.Messages.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray();
        var unreadMessageIds = messages
            .Where(x => x.CreatedAt > participant.LastReadAt && !Memory.Application.ProjectContext.Matches(x.SenderProjectId, reader))
            .Select(x => x.Id)
            .ToArray();
        return new(
            thread.Id,
            thread.HostProjectId,
            thread.Title,
            thread.Status,
            thread.Participants.Select(x => x.ProjectId).OrderBy(x => x).ToArray(),
            messages.Select(x => new DiscussionMessageResult(x.Id, x.SenderProjectId, x.Content, x.CreatedAt)).ToArray(),
            thread.CreatedAt,
            thread.UpdatedAt,
            reader,
            unreadMessageIds,
            thread.ArchivedAt);
    }

    private static void EnsureNotArchived(DiscussionThread thread)
    {
        if (thread.ArchivedAt.HasValue) throw new InvalidOperationException("Discussion thread is archived. Restore it before making changes.");
    }
}
