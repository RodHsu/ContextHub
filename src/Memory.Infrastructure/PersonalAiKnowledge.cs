using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Memory.Infrastructure;

public sealed class PersonalAiKnowledge(
    MemoryDbContext db, IRequestActorAccessor actors, IMemoryService memories, IClock clock) : IPersonalAiKnowledge
{
    private static PersonalAiException Changed() => new("source_changed");
    private static PersonalAiException Denied() => new("source_denied");
    private static PersonalAiException Review() => new("review_required");

    private ContextHubRequestActor Owner()
    {
        var actor = actors.Current;
        if (!actor.IsAuthenticated || actor.IsServiceActor || !actor.HasUser ||
            actor.TenantId == Guid.Empty || actor.UserId == Guid.Empty || !actor.HasScope(SecurityScopes.MemoryRead))
            throw Denied();
        return actor;
    }

    private async Task AuthorizeAsync(ContextHubRequestActor actor, string[] projects, bool write, CancellationToken ct)
    {
        if (projects.Any(p => string.IsNullOrWhiteSpace(p) || p == ProjectContext.AllProjectIdsSentinel ||
            !ActorAuthorization.IsProjectAllowed(actor, p, write)) ||
            (write && !actor.HasScope(SecurityScopes.MemoryWrite)) ||
            (projects.Any(ProjectContext.IsUser) && (!actor.HasScope(SecurityScopes.PreferencesRead) ||
                (write && !actor.HasScope(SecurityScopes.PreferencesWrite)))))
            throw Denied();
        var keys = ProjectContext.IdentityKeys(projects);
        if (await db.TenantProjectGrants.AsNoTracking().AnyAsync(grant => grant.TenantId == actor.TenantId &&
            keys.Contains(ProjectContext.IdentityKey(grant.ProjectId)) && (!grant.CanRead || (write && !grant.CanWrite)), ct))
            throw Denied();
    }

    public async Task<PersonalAiSource[]> ReadAsync(PersonalAiSettings settings, DateTimeOffset? since, int offset, int limit, CancellationToken ct)
    {
        var actor = Owner();
        if (offset < 0 || limit < 1) throw Denied();
        var projects = settings.Projects.Where(p => !ProjectContext.IsShared(p) && !ProjectContext.IsUser(p))
            .Distinct(ProjectContext.IdentityComparer).ToArray();
        var scope = projects.ToList();
        if (settings.Shared) scope.Add(ProjectContext.SharedProjectId);
        if (settings.Preferences) scope.Add(ProjectContext.UserProjectId);
        if (scope.Count == 0) return [];
        await AuthorizeAsync(actor, scope.ToArray(), false, ct);

        // Apply the offset after eligibility checks so an excluded row never shortens a page.
        var selected = new List<PersonalAiSource>();
        var keys = ProjectContext.IdentityKeys(scope);
        var items = db.MemoryItems.AsNoTracking()
            .Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId &&
                keys.Contains(ProjectContext.IdentityKey(x.ProjectId)) && x.Status == MemoryStatus.Active &&
                x.AuthorityState == MemoryAuthorityState.Current && x.SupersededById == null &&
                (since == null || x.UpdatedAt >= since)).OrderBy(x => x.Id);
        await foreach (var row in items.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (Source(row) is not { } source || offset-- > 0) continue;
            selected.Add(source);
            if (selected.Count == limit) return selected.ToArray();
        }
        if (settings.Insights && projects.Length > 0)
        {
            var projectKeys = ProjectContext.IdentityKeys(projects);
            var insights = ChatGptProposalService.ExcludeProposals(db.ConversationInsights.AsNoTracking())
                .Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId &&
                    projectKeys.Contains(ProjectContext.IdentityKey(x.ProjectId)) && x.PromotedMemoryId == null &&
                    (x.PromotionStatus == ConversationPromotionStatus.Pending || x.PromotionStatus == ConversationPromotionStatus.Failed) &&
                    (since == null || x.UpdatedAt >= since)).OrderBy(x => x.Id);
            await foreach (var row in insights.AsAsyncEnumerable().WithCancellation(ct))
            {
                if (Source(row) is not { } source || offset-- > 0) continue;
                selected.Add(source);
                if (selected.Count == limit) break;
            }
        }
        return selected.ToArray();
    }

    public async Task ValidateAsync(PersonalAiSource[] sources, CancellationToken ct)
    {
        var actor = Owner();
        if (sources.Length == 0 || sources.Select(s => s.Id).Distinct().Count() != sources.Length) throw Denied();
        await AuthorizeAsync(actor, sources.Select(s => s.Project).Distinct(ProjectContext.IdentityComparer).ToArray(), false, ct);
        var memoryIds = sources.Where(s => s.Kind is "Preference" or "Memory").Select(s => s.Id).ToArray();
        var insightIds = sources.Where(s => s.Kind == "Insight").Select(s => s.Id).ToArray();
        var current = new HashSet<PersonalAiSource?>();
        if (memoryIds.Length > 0)
        {
            var rows = await db.MemoryItems.AsNoTracking().Where(x => x.TenantId == actor.TenantId &&
                x.OwnerUserId == actor.UserId && memoryIds.Contains(x.Id)).ToListAsync(ct);
            foreach (var row in rows) current.Add(Source(row));
        }
        if (insightIds.Length > 0)
        {
            var rows = await db.ConversationInsights.AsNoTracking().Where(x => x.TenantId == actor.TenantId &&
                x.OwnerUserId == actor.UserId && insightIds.Contains(x.Id)).ToListAsync(ct);
            foreach (var row in rows) current.Add(Source(row));
        }
        if (!current.SetEquals(sources)) throw Changed();
    }

    // Do not forward metadata, source references, tool output, raw conversations or unverified derived summaries.
    private static readonly Regex Restricted = new(
        @"(?:\b(?:api[-_ ]?key|password|pwd|secret|token|authorization|cookie|private[-_ ]?key)\s*[:=]|\bBearer\s+\S+|-----BEGIN [^-]*PRIVATE KEY-----|\b(?:sk-|ghp_|AKIA|AIza)[a-z0-9_-]{12,}|://[^/\s]+:[^/\s]+@)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex BlockedTag = new(
        @"(?:protected|legal|confidential|sensitive|secret|credential|token|private|no[-_ ]?(?:export|ai|egress|external)|local[-_ ]?only|tool-call|chatgpt-proposal|禁止外送|機密)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static bool CanSend(string title, string content, string[] tags, string metadata, bool preference)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(content) ||
            title.Length > 512 || content.Length > 32000 || tags.Any(tag => BlockedTag.IsMatch(tag)) ||
            Restricted.IsMatch(title) || Restricted.IsMatch(content)) return false;
        try
        {
            using var json = JsonDocument.Parse(metadata);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.EnumerateObject().All(p =>
                preference ? p.Name is "kind" or "rationale" :
                p.Name == "origin" && p.Value.ValueKind == JsonValueKind.String &&
                    p.Value.GetString() is "agent-summary" or "session-summary");
        }
        catch (JsonException) { return false; }
    }

    internal static PersonalAiSource? Source(MemoryItem row)
    {
        bool preference = ProjectContext.IsUser(row.ProjectId);
        if (row.Status != MemoryStatus.Active || row.AuthorityState != MemoryAuthorityState.Current ||
            row.SupersededById.HasValue || DurableMemoryGovernancePolicy.IsSystemProjectMetadata(row) ||
            !CanSend(row.Title, row.Content, row.Tags, row.MetadataJson, preference)) return null;
        if (preference)
        {
            if (row.MemoryType != MemoryType.Preference || row.Scope != MemoryScope.User || row.IsReadOnly ||
                row.SourceType != "user-preference" || string.IsNullOrWhiteSpace(row.SourceRef) ||
                row.ExternalKey != "user-preference:" + row.SourceRef.Trim().ToLowerInvariant()) return null;
        }
        else if (row.Scope == MemoryScope.User || row.MemoryType == MemoryType.Preference ||
            (row.IsReadOnly && !ProjectContext.IsShared(row.ProjectId)) ||
            row.SourceType.ToLowerInvariant() is not ("manual" or "repo" or "github" or "conversation" or
                "conversation-auto" or "personal-ai" or "agent" or "mcp" or "user")) return null;
        return new(row.Id, preference ? "Preference" : "Memory", row.ProjectId, row.Title, row.Content, Stamp(row));
    }

    internal static PersonalAiSource? Source(ConversationInsight row)
    {
        if (row.PromotionStatus is not (ConversationPromotionStatus.Pending or ConversationPromotionStatus.Failed) ||
            row.PromotedMemoryId.HasValue || row.InsightType == ConversationInsightType.PreferenceCandidate ||
            ProjectContext.IsUser(row.ProjectId) || ProjectContext.IsShared(row.ProjectId) ||
            ChatGptProposalService.IsProposal(row) || row.SourceRef.StartsWith("tool:", StringComparison.OrdinalIgnoreCase) ||
            !CanSend(row.Title, row.Summary, row.Tags, row.MetadataJson, false)) return null;
        return new(row.Id, "Insight", row.ProjectId, row.Title, row.Summary, Stamp(row));
    }

    private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static string Stamp(MemoryItem x) => Hash(new
    {
        x.TenantId,
        x.OwnerUserId,
        x.Id,
        x.ProjectId,
        x.Version,
        x.Title,
        x.Content,
        x.Summary,
        x.Tags,
        x.Status,
        x.MetadataJson,
        x.ExternalKey,
        x.AuthorityState,
        x.SupersedesId,
        x.SupersededById,
        x.SuccessorEvidenceId,
        x.SourceType,
        x.SourceRef,
        x.IsReadOnly,
        x.MemoryType,
        x.Scope,
        x.ValidUntil,
        x.Importance,
        x.Confidence
    });
    private static string Stamp(ConversationInsight x) => Hash(new
    {
        x.TenantId,
        x.OwnerUserId,
        x.Id,
        x.ProjectId,
        x.Title,
        x.Content,
        x.Summary,
        x.Tags,
        x.MetadataJson,
        x.PromotionStatus,
        x.PromotedMemoryId,
        x.InsightType,
        x.UpdatedAt,
        x.Error,
        x.GovernanceRunId
    });

    private sealed record Before(Guid Id, string Summary, string[] Tags, string Content);
    private sealed record PriorInsight(Guid Id, ConversationPromotionStatus Status, string Error, string After);
    private sealed record Receipt(Guid Tenant, Guid Owner, string Project, string Action, Before Item, string After,
        Before? Target = null, string? TargetAfter = null, PriorInsight? Insight = null);
    private static Before Snapshot(MemoryItem row) => new(row.Id, row.Summary, row.Tags, row.Content);

    // The transaction belongs to the caller and also saves the encrypted undo receipt.
    private async Task GuardAsync(ContextHubRequestActor actor, string project, Guid[] ids, Guid? insight, CancellationToken ct)
    {
        if (ProjectContext.IsShared(project)) throw new PersonalAiException("shared_read_only");
        await AuthorizeAsync(actor, [project], true, ct);
        if (db.Database.CurrentTransaction?.GetDbTransaction() is not NpgsqlTransaction tx) throw Denied();
        var key = ProjectContext.IdentityKey(project);
        var tenant = actor.TenantId!.Value;
        var targets = ids.Order().Select(id => new ScheduledGovernanceClaimFence(key, ScheduledGovernanceResourceKind.MemoryItem, id, 0)).ToList();
        if (insight.HasValue) targets.Add(new(key, ScheduledGovernanceResourceKind.ConversationInsight, insight.Value, 0));
        if (!await ScheduledGovernanceResourceClaimStore.TryLockAsync(tx, tenant, targets, ct))
            throw new PersonalAiException("source_busy");
        foreach (var target in targets)
        {
            // A concurrent first claim must also conflict under REPEATABLE READ.
            var acquired = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO authority.scheduled_governance_resource_claims AS claim
                    (tenant_id, project_key, resource_kind, resource_id, fence)
                VALUES ({tenant}, {key}, {(short)target.Kind}, {target.ResourceId}, 1)
                ON CONFLICT (tenant_id, project_key, resource_kind, resource_id) DO UPDATE
                SET fence = claim.fence + 1
                WHERE claim.token_hash IS NULL OR claim.expires_at <= clock_timestamp()
                """, ct);
            if (acquired != 1) throw new PersonalAiException("source_busy");
        }
    }

    private async Task<MemoryItem[]> LockMemoriesAsync(ContextHubRequestActor actor, string project, Guid id, Guid? target, CancellationToken ct)
    {
        var rows = await db.LoadLockedArtifactPairAsync(id, target ?? id, actor.TenantId!.Value, actor.UserId!.Value, project, ct);
        if (rows.Count != (target.HasValue ? 2 : 1) || rows.Any(row => row.IsReadOnly)) throw Changed();
        foreach (var row in rows)
        {
            var tracked = db.MemoryItems.Local.FindEntry(row.Id);
            if (tracked != null && Stamp(tracked.Entity) != Stamp(row))
            {
                if (tracked.State != EntityState.Unchanged) throw Changed();
                tracked.State = EntityState.Detached;
            }
        }
        return rows.OrderByDescending(row => row.Id == id).ToArray();
    }

    private async Task<ConversationInsight> LockInsightAsync(ContextHubRequestActor actor, string project, Guid id, CancellationToken ct)
    {
        var rows = await db.ConversationInsights.FromSqlInterpolated($"""
            SELECT * FROM conversation_insights WHERE id={id} AND tenant_id={actor.TenantId!.Value}
                AND owner_user_id={actor.UserId!.Value} AND public.project_identity_equals(project_id,{project})
            FOR UPDATE
            """).AsNoTracking().ToListAsync(ct);
        var row = rows.SingleOrDefault() ?? throw Changed();
        var tracked = db.ConversationInsights.Local.FindEntry(id);
        if (tracked != null)
        {
            if (Stamp(tracked.Entity) == Stamp(row)) return tracked.Entity;
            if (tracked.State != EntityState.Unchanged) throw Changed();
            tracked.State = EntityState.Detached;
        }
        db.ConversationInsights.Attach(row);
        return row;
    }

    internal static void ValidateAction(PersonalAiSource source, PersonalAiSuggestion suggestion, bool automatic)
    {
        if (suggestion.Id != source.Id || source.Id == Guid.Empty ||
            (suggestion.Action == "Merge") != suggestion.TargetId.HasValue || suggestion.TargetId == source.Id ||
            ProjectContext.IsShared(source.Project)) throw Denied();
        var permitted = source.Kind switch
        {
            "Memory" => suggestion.Action is "Summary" or "Tags" or "Merge" or "Archive",
            "Insight" => suggestion.Action == "Extract",
            "Preference" => suggestion.Action == "Preference",
            _ => false
        };
        if (!permitted) throw Denied();
        if (automatic && source.Kind != "Memory") throw Review();
        if (suggestion.Action is not ("Merge" or "Archive") &&
            (string.IsNullOrWhiteSpace(suggestion.Value) || suggestion.Value.Length > 8000 ||
             suggestion.Value.Contains('\0') || Restricted.IsMatch(suggestion.Value))) throw Denied();
    }

    private static bool Protected(MemoryItem row) =>
        row.Importance >= 0.85m || row.Confidence >= 0.95m || row.SupersedesId.HasValue || row.SuccessorEvidenceId.HasValue;

    internal static void CheckMerge(MemoryItem row, MemoryItem target, bool automatic)
    {
        if (row.Id == target.Id || !ProjectContext.Matches(row.ProjectId, target.ProjectId) ||
            row.TenantId != target.TenantId || row.OwnerUserId != target.OwnerUserId ||
            row.MemoryType != target.MemoryType || row.Scope != target.Scope ||
            row.SupersedesId.HasValue || target.SupersedesId.HasValue) throw Denied();
        if (automatic && (Protected(row) || Protected(target) || row.Title != target.Title || row.Content != target.Content ||
            row.Summary != target.Summary || row.ValidUntil != target.ValidUntil)) throw Review();
    }

    private static string Join(string first, string second) =>
        first == second || string.IsNullOrWhiteSpace(second) ? first :
            string.IsNullOrWhiteSpace(first) ? second : first + "\n\n" + second;

    private async Task ChangePreferenceAsync(MemoryItem row, string value, CancellationToken ct)
    {
        var metadata = UserPreferenceMetadataSerializer.Deserialize(row.MetadataJson);
        var result = await memories.UpsertUserPreferenceAsync(new(row.SourceRef, metadata.Kind, row.Title,
            value, metadata.Rationale, row.Tags, row.Importance, row.Confidence), ct);
        if (result.Id != row.Id) throw Changed();
    }

    public async Task<string> ApplyAsync(PersonalAiSource[] sources, PersonalAiSuggestion suggestion, bool automatic, CancellationToken ct)
    {
        var actor = Owner();
        var source = sources.SingleOrDefault(s => s.Id == suggestion.Id) ?? throw Denied();
        ValidateAction(source, suggestion, automatic);
        var targetId = suggestion.TargetId;
        var project = source.Project;
        if (source.Kind == "Insight")
        {
            await GuardAsync(actor, project, [], source.Id, ct);
            return await ExtractAsync(actor, source, suggestion.Value, ct);
        }

        await GuardAsync(actor, project, targetId.HasValue ? [source.Id, targetId.Value] : [source.Id], null, ct);
        var rows = await LockMemoriesAsync(actor, project, source.Id, targetId, ct);
        var row = rows[0];
        if (Source(row) != source) throw Changed();
        var before = Snapshot(row);
        Before? other = null;
        switch (suggestion.Action)
        {
            case "Summary":
                await memories.UpdateAsync(new(row.Id, Summary: suggestion.Value.Trim(), ProjectId: project), ct);
                break;
            case "Tags":
                var tags = suggestion.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (tags.Length is 0 or > 24 || tags.Any(t => t.Length > 64 || t.Any(char.IsControl) || BlockedTag.IsMatch(t))) throw Denied();
                await memories.UpdateAsync(new(row.Id, Tags: row.Tags.Union(tags, StringComparer.OrdinalIgnoreCase).ToArray(), ProjectId: project), ct);
                break;
            case "Preference":
                await ChangePreferenceAsync(row, suggestion.Value, ct);
                break;
            case "Archive":
                if (row.SupersedesId.HasValue || row.SuccessorEvidenceId.HasValue) throw Denied();
                if (automatic && (Protected(row) || !row.ValidUntil.HasValue || row.ValidUntil > clock.UtcNow)) throw Review();
                await memories.ArchiveAsync(new(row.Id, project), ct);
                break;
            case "Merge":
                var target = rows[1];
                var reviewed = sources.SingleOrDefault(s => s.Id == target.Id) ?? throw Denied();
                if (Source(target) != reviewed) throw Changed();
                CheckMerge(row, target, automatic);
                other = Snapshot(target);
                await memories.UpdateAsync(new(target.Id, Content: Join(target.Content, row.Content),
                    Summary: Join(target.Summary, row.Summary), Tags: target.Tags.Union(row.Tags, StringComparer.OrdinalIgnoreCase).ToArray(),
                    ProjectId: project), ct);
                await memories.ArchiveAsync(new(row.Id, project, Reason: $"Merged into {target.Id:D}"), ct);
                break;
            default: throw Denied();
        }
        var after = await LockMemoriesAsync(actor, project, row.Id, targetId, ct);
        return JsonSerializer.Serialize(new Receipt(actor.TenantId!.Value, actor.UserId!.Value, project,
            suggestion.Action, before, Stamp(after[0]), other, other == null ? null : Stamp(after[1])));
    }

    private async Task<string> ExtractAsync(ContextHubRequestActor actor, PersonalAiSource source, string value, CancellationToken ct)
    {
        var row = await LockInsightAsync(actor, source.Project, source.Id, ct);
        if (Source(row) != source) throw Changed();
        var status = row.PromotionStatus;
        var error = row.Error;
        var type = row.InsightType switch
        {
            ConversationInsightType.Fact => MemoryType.Fact,
            ConversationInsightType.Decision => MemoryType.Decision,
            ConversationInsightType.Episode => MemoryType.Episode,
            ConversationInsightType.Artifact => MemoryType.Artifact,
            _ => throw Denied()
        };
        var created = await memories.UpsertAsync(new($"personal-ai:{Guid.NewGuid():N}", MemoryScope.Project, type,
            row.Title, value, row.Summary, "personal-ai", row.Id.ToString("D"), ["personal-ai"], row.Importance,
            row.Confidence, ProjectId: row.ProjectId), ct);
        row.PromotedMemoryId = created.Id;
        row.PromotionStatus = ConversationPromotionStatus.Promoted;
        row.Error = string.Empty;
        row.UpdatedAt = Timestamp();
        await db.SaveChangesAsync(ct);
        var added = (await LockMemoriesAsync(actor, row.ProjectId, created.Id, null, ct))[0];
        return JsonSerializer.Serialize(new Receipt(actor.TenantId!.Value, actor.UserId!.Value, row.ProjectId,
            "Extract", new(added.Id, "", [], ""), Stamp(added), Insight: new(row.Id, status, error, Stamp(row))));
    }

    private DateTimeOffset Timestamp()
    {
        var now = clock.UtcNow;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    public async Task RestoreAsync(string receipt, CancellationToken ct)
    {
        var actor = Owner();
        var data = JsonSerializer.Deserialize<Receipt>(receipt) ?? throw Denied();
        if (data.Tenant != actor.TenantId || data.Owner != actor.UserId) throw Denied();
        var project = data.Project;
        var item = data.Item;
        await GuardAsync(actor, project, data.Target is { } target ? [item.Id, target.Id] : [item.Id], data.Insight?.Id, ct);
        var rows = await LockMemoriesAsync(actor, project, item.Id, data.Target?.Id, ct);
        if (Stamp(rows[0]) != data.After || (data.Target != null && Stamp(rows[1]) != data.TargetAfter)) throw Changed();
        switch (data.Action)
        {
            case "Summary":
            case "Tags":
                await memories.UpdateAsync(new(item.Id, Summary: item.Summary, Tags: item.Tags, ProjectId: project), ct);
                break;
            case "Preference":
                await ChangePreferenceAsync(rows[0], item.Content, ct);
                break;
            case "Merge" when data.Target is { } prior:
                await memories.UpdateAsync(new(prior.Id, Content: prior.Content, Summary: prior.Summary, Tags: prior.Tags, ProjectId: project), ct);
                goto case "Archive";
            case "Archive":
                await memories.ArchiveAsync(new(item.Id, project, Archived: false), ct);
                break;
            case "Extract" when data.Insight is { } insight:
                var row = await LockInsightAsync(actor, project, insight.Id, ct);
                if (Stamp(row) != insight.After || row.PromotedMemoryId != item.Id) throw Changed();
                await memories.ArchiveAsync(new(item.Id, project), ct);
                row.PromotionStatus = insight.Status;
                row.PromotedMemoryId = null;
                row.Error = insight.Error;
                row.UpdatedAt = Timestamp();
                await db.SaveChangesAsync(ct);
                break;
            default: throw Denied();
        }
    }
}
