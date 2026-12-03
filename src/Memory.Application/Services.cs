using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Memory.Domain;

namespace Memory.Application;

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public sealed class ChunkingService : IChunkingService
{
    public IReadOnlyList<ChunkDraft> Chunk(MemoryType memoryType, string sourceType, string content)
    {
        var normalizedSourceType = sourceType ?? string.Empty;
        var kind = ResolveChunkKind(memoryType, normalizedSourceType);
        var (targetTokens, overlap) = ResolveChunkWindow(kind);
        var segments = ExpandSegments(kind, content, targetTokens);

        if (segments.Length == 0)
        {
            return [new ChunkDraft(kind, 0, content.Trim(), "{}")];
        }

        var results = new List<ChunkDraft>();
        var currentSegments = new List<string>();
        var currentTokens = 0;

        foreach (var segment in segments)
        {
            var trimmed = segment.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            var segmentTokens = ApproximateTokenCount(trimmed);
            if (currentTokens > 0 && currentTokens + segmentTokens > targetTokens)
            {
                AddChunk(results, kind, currentSegments, currentTokens);
                currentSegments = BuildOverlapSegments(currentSegments, overlap);
                currentTokens = currentSegments.Sum(ApproximateTokenCount);
                while (currentTokens > 0 && currentTokens + segmentTokens > targetTokens && currentSegments.Count > 0)
                {
                    currentTokens -= ApproximateTokenCount(currentSegments[0]);
                    currentSegments.RemoveAt(0);
                }
            }

            currentSegments.Add(trimmed);
            currentTokens += segmentTokens;
        }

        if (currentSegments.Count > 0)
        {
            AddChunk(results, kind, currentSegments, currentTokens);
        }

        return results.Count == 0 ? [new ChunkDraft(kind, 0, content.Trim(), "{}")] : results;
    }

    internal static int ApproximateTokenCount(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var count = 0;
        for (var index = 0; index < text.Length;)
        {
            var current = text[index];
            if (char.IsWhiteSpace(current))
            {
                index++;
                continue;
            }

            if (IsCjkLike(current))
            {
                count++;
                index++;
                continue;
            }

            if (IsAsciiWordLike(current))
            {
                var start = index;
                while (index < text.Length && IsAsciiWordLike(text[index]))
                {
                    index++;
                }

                count += Math.Max(1, (int)Math.Ceiling((index - start) / 4d));
                continue;
            }

            if (char.IsLetterOrDigit(current))
            {
                var start = index;
                while (index < text.Length && char.IsLetterOrDigit(text[index]) && !IsAsciiWordLike(text[index]) && !IsCjkLike(text[index]))
                {
                    index++;
                }

                count += Math.Max(1, (int)Math.Ceiling((index - start) / 2d));
                continue;
            }

            count++;
            index++;
        }

        return count;
    }

    private static (int TargetTokens, int Overlap) ResolveChunkWindow(ChunkKind kind)
        => kind switch
        {
            ChunkKind.Code => (180, 40),
            ChunkKind.Log => (220, 30),
            _ => (360, 60)
        };

    private static string[] ExpandSegments(ChunkKind kind, string content, int targetTokens)
    {
        var segments = kind switch
        {
            ChunkKind.Code => content.Split(["\r\n\r\n", "\n\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            ChunkKind.Log => content.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            _ => content.Split(["\r\n\r\n", "\n\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        };

        var results = new List<string>();
        foreach (var segment in segments)
        {
            AppendExpandedSegments(results, kind, segment, targetTokens);
        }

        return results.ToArray();
    }

    private static void AppendExpandedSegments(List<string> results, ChunkKind kind, string segment, int targetTokens)
    {
        var trimmed = segment.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        if (ApproximateTokenCount(trimmed) <= targetTokens)
        {
            results.Add(trimmed);
            return;
        }

        var refinedSegments = SplitOversizedSegment(kind, trimmed);
        if (refinedSegments.Count > 1)
        {
            foreach (var refined in refinedSegments)
            {
                AppendExpandedSegments(results, kind, refined, targetTokens);
            }

            return;
        }

        foreach (var slice in SplitByEstimatedTokens(trimmed, targetTokens))
        {
            if (!string.IsNullOrWhiteSpace(slice))
            {
                results.Add(slice.Trim());
            }
        }
    }

    private static IReadOnlyList<string> SplitOversizedSegment(ChunkKind kind, string text)
    {
        var refined = kind switch
        {
            ChunkKind.Code => SplitByLine(text),
            ChunkKind.Log => SplitByLine(text),
            _ => SplitDocumentSegment(text)
        };

        return refined.Count > 1 ? refined : SplitByClause(text);
    }

    private static List<string> SplitByLine(string text)
        => text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static x => !string.IsNullOrWhiteSpace(x))
            .ToList();

    private static IReadOnlyList<string> SplitDocumentSegment(string text)
    {
        var results = new List<string>();
        var builder = new StringBuilder();

        foreach (var current in text)
        {
            builder.Append(current);

            if (IsSentenceBoundary(current))
            {
                FlushBuilder(results, builder);
            }
        }

        FlushBuilder(results, builder);
        return results;
    }

    private static IReadOnlyList<string> SplitByClause(string text)
    {
        var results = new List<string>();
        var builder = new StringBuilder();

        foreach (var current in text)
        {
            builder.Append(current);

            if (IsClauseBoundary(current))
            {
                FlushBuilder(results, builder);
            }
        }

        FlushBuilder(results, builder);
        return results;
    }

    private static IReadOnlyList<string> SplitByEstimatedTokens(string text, int targetTokens)
    {
        var results = new List<string>();
        var builder = new StringBuilder();
        double currentTokens = 0;

        foreach (var current in text)
        {
            builder.Append(current);
            currentTokens += ApproximateTokenWeight(current);

            if (currentTokens < targetTokens)
            {
                continue;
            }

            FlushBuilder(results, builder);
            currentTokens = 0;
        }

        FlushBuilder(results, builder);
        return results;
    }

    private static void AddChunk(List<ChunkDraft> results, ChunkKind kind, IReadOnlyList<string> segments, int estimatedTokens)
    {
        if (segments.Count == 0)
        {
            return;
        }

        var separator = kind == ChunkKind.Log ? Environment.NewLine : Environment.NewLine + Environment.NewLine;
        var text = string.Join(separator, segments).Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var metadata = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["strategy"] = "heuristic-v2",
            ["estimatedTokens"] = estimatedTokens
        });
        results.Add(new ChunkDraft(kind, results.Count, text, metadata));
    }

    private static List<string> BuildOverlapSegments(IReadOnlyList<string> segments, int overlapTokens)
    {
        var overlap = new List<string>();
        var consumed = 0;

        for (var index = segments.Count - 1; index >= 0; index--)
        {
            var segment = segments[index];
            var segmentTokens = ApproximateTokenCount(segment);
            if (overlap.Count > 0 && consumed + segmentTokens > overlapTokens)
            {
                break;
            }

            overlap.Insert(0, segment);
            consumed += segmentTokens;
        }

        return overlap;
    }

    private static void FlushBuilder(List<string> results, StringBuilder builder)
    {
        if (builder.Length == 0)
        {
            return;
        }

        var value = builder.ToString().Trim();
        builder.Clear();
        if (!string.IsNullOrWhiteSpace(value))
        {
            results.Add(value);
        }
    }

    private static bool IsAsciiWordLike(char value)
        => value is >= 'a' and <= 'z'
            or >= 'A' and <= 'Z'
            or >= '0' and <= '9'
            or '_';

    private static bool IsCjkLike(char value)
        => value is >= '\u3400' and <= '\u4DBF'
            or >= '\u4E00' and <= '\u9FFF'
            or >= '\u3040' and <= '\u30FF'
            or >= '\uAC00' and <= '\uD7AF'
            or >= '\u1100' and <= '\u11FF';

    private static bool IsSentenceBoundary(char value)
        => value is '.' or '!' or '?' or '。' or '！' or '？' or '\n' or '\r';

    private static bool IsClauseBoundary(char value)
        => value is ',' or ';' or ':' or '，' or '；' or '：' or '、';

    private static double ApproximateTokenWeight(char value)
    {
        if (char.IsWhiteSpace(value))
        {
            return 0;
        }

        if (IsCjkLike(value))
        {
            return 1;
        }

        if (IsAsciiWordLike(value))
        {
            return 0.25;
        }

        if (char.IsLetterOrDigit(value))
        {
            return 0.5;
        }

        return 1;
    }

    private static ChunkKind ResolveChunkKind(MemoryType memoryType, string sourceType)
    {
        if (memoryType == MemoryType.Episode || sourceType.Contains("log", StringComparison.OrdinalIgnoreCase))
        {
            return ChunkKind.Log;
        }

        if (sourceType.Contains("code", StringComparison.OrdinalIgnoreCase))
        {
            return ChunkKind.Code;
        }

        return ChunkKind.Document;
    }
}

public sealed class MemoryService(
    IApplicationDbContext dbContext,
    IChunkingService chunkingService,
    IHybridSearchStore searchStore,
    IEmbeddingProvider embeddingProvider,
    ICacheVersionStore cacheStore,
    IRedisObjectCache objectCache,
    IRedisCachePolicy cachePolicy,
    IBackgroundJobQueue jobQueue,
    IClock clock,
    IInstanceBehaviorSettingsAccessor behaviorSettingsAccessor,
    IRetrievalTelemetryService retrievalTelemetryService,
    ITokenCountingService tokenCountingService,
    IRequestActorAccessor actorAccessor,
    IMaintenanceCoordinator maintenanceCoordinator,
    IProjectInformationService projectInformationService,
    ISuggestedActionReconciliationService suggestedActionReconciliationService,
    ICacheMetricsRecorder? cacheMetrics = null) : IMemoryService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<MemoryDocument> UpsertAsync(MemoryUpsertRequest request, CancellationToken cancellationToken)
    {
        MemoryScoreContract.Validate(request);
        await EnsureWriteAllowedUnlessServiceAsync("memory_upsert", cancellationToken);
        var externalKey = NormalizeRequiredText(request.ExternalKey, nameof(request.ExternalKey));
        var title = NormalizeRequiredText(request.Title, nameof(request.Title));
        var content = request.Content ?? string.Empty;
        var summary = NormalizeSummary(request.Summary, title, content);
        var sourceType = NormalizeSourceType(request.SourceType);
        var sourceRef = NormalizeSourceRef(request.SourceRef, externalKey);
        var tags = NormalizeTags(request.Tags);
        var metadataJson = NormalizeMetadataJson(request.MetadataJson);
        var projectId = ProjectContext.Normalize(request.ProjectId, ResolveDefaultProjectId(request.Scope, request.MemoryType));
        EnsureWritableProject(projectId, allowSharedLayer: IsSummaryWrite(request));
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, IsUserPreference(request.Scope, request.MemoryType) ? SecurityScopes.PreferencesWrite : SecurityScopes.MemoryWrite);
        EnsureProjectAllowed(actor, projectId, write: true);

        var entity = await dbContext.MemoryItems
            .Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, projectId) && x.ExternalKey == externalKey)
            .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId))
            .FirstOrDefaultAsync(cancellationToken);
        var previousType = entity?.MemoryType;

        if (entity is null)
        {
            var now = clock.UtcNow;
            entity = new MemoryItem
            {
                ProjectId = projectId,
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ExternalKey = externalKey,
                Scope = request.Scope,
                MemoryType = request.MemoryType,
                Title = title,
                Content = content,
                Summary = summary,
                SourceType = sourceType,
                SourceRef = sourceRef,
                Tags = tags,
                Importance = request.Importance,
                Confidence = request.Confidence,
                MetadataJson = metadataJson,
                IsReadOnly = Memory.Application.ProjectContext.Matches(projectId, ProjectContext.SharedProjectId),
                CreatedAt = now,
                UpdatedAt = now,
                ValidFrom = now
            };
            await dbContext.MemoryItems.AddAsync(entity, cancellationToken);
        }
        else
        {
            EnsureMemoryWritable(entity, allowSharedLayer: IsSummaryWrite(request));
            entity.Scope = request.Scope;
            entity.MemoryType = request.MemoryType;
            entity.Title = title;
            entity.Content = content;
            entity.Summary = summary;
            entity.SourceType = sourceType;
            entity.SourceRef = sourceRef;
            entity.Tags = tags;
            entity.Importance = request.Importance;
            entity.Confidence = request.Confidence;
            entity.MetadataJson = metadataJson;
            entity.IsReadOnly = Memory.Application.ProjectContext.Matches(projectId, ProjectContext.SharedProjectId);
            entity.Version += 1;
            entity.UpdatedAt = clock.UtcNow;
        }

        await AddRevisionAsync(entity, "upsert", cancellationToken);
        await ReplaceChunksAsync(entity, content, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await InvalidateMemoryCachesAsync(entity.ProjectId, actor, cancellationToken);

        if (!entity.IsReadOnly)
        {
            await EnqueueReindexAsync(new EnqueueReindexRequest(MemoryItemId: entity.Id, ProjectId: entity.ProjectId), cancellationToken);
        }

        var behavior = await behaviorSettingsAccessor.GetCurrentAsync(cancellationToken);
        if (behavior.SharedSummaryAutoRefreshEnabled &&
            ShouldAutoRefreshSharedSummary(previousType, entity.MemoryType, entity.IsReadOnly, entity.ProjectId))
        {
            await EnqueuePendingSummaryRefreshIfNeededAsync(entity.ProjectId, cancellationToken);
        }

        return Map(entity);
    }

    public async Task<MemoryDocument> UpdateAsync(MemoryUpdateRequest request, CancellationToken cancellationToken)
    {
        MemoryScoreContract.Validate(request);
        await EnsureWriteAllowedUnlessServiceAsync("memory_update", cancellationToken);
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        var entity = await LoadMemoryForWriteAsync(request.Id, request.ProjectId, actor, cancellationToken);
        var previousType = entity.MemoryType;

        EnsureMemoryWritable(entity);

        entity.Title = request.Title ?? entity.Title;
        entity.Content = request.Content ?? entity.Content;
        entity.Summary = request.Summary ?? entity.Summary;
        entity.Tags = request.Tags?.ToArray() ?? entity.Tags;
        entity.Importance = request.Importance ?? entity.Importance;
        entity.Confidence = request.Confidence ?? entity.Confidence;
        entity.MetadataJson = request.MetadataJson ?? entity.MetadataJson;
        entity.Version += 1;
        entity.UpdatedAt = clock.UtcNow;

        await AddRevisionAsync(entity, "update", cancellationToken);
        await ReplaceChunksAsync(entity, entity.Content, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);
        await InvalidateMemoryCachesAsync(entity.ProjectId, actor, cancellationToken);
        await EnqueueReindexAsync(new EnqueueReindexRequest(MemoryItemId: entity.Id, ProjectId: entity.ProjectId), cancellationToken);

        var behavior = await behaviorSettingsAccessor.GetCurrentAsync(cancellationToken);
        if (behavior.SharedSummaryAutoRefreshEnabled &&
            ShouldAutoRefreshSharedSummary(previousType, entity.MemoryType, entity.IsReadOnly, entity.ProjectId))
        {
            await EnqueuePendingSummaryRefreshIfNeededAsync(entity.ProjectId, cancellationToken);
        }

        return Map(entity);
    }

    public async Task<MemoryDocument> ArchiveAsync(MemoryArchiveRequest request, CancellationToken cancellationToken)
    {
        await EnsureWriteAllowedUnlessServiceAsync("memory_archive", cancellationToken);
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        var entity = await LoadMemoryForWriteAsync(request.Id, request.ProjectId, actor, cancellationToken);
        EnsureMemoryWritable(entity);

        var targetStatus = request.Archived ? MemoryStatus.Archived : MemoryStatus.Active;
        if (entity.Status == targetStatus)
        {
            if (await suggestedActionReconciliationService.ReconcileForMemoriesAsync(
                    [entity.Id],
                    [entity.ProjectId],
                    cancellationToken) > 0)
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }

            return Map(entity);
        }

        entity.Status = targetStatus;
        entity.Version += 1;
        entity.UpdatedAt = clock.UtcNow;

        await AddRevisionAsync(entity, request.Archived ? "archive" : "restore", cancellationToken);
        await suggestedActionReconciliationService.ReconcileForMemoriesAsync(
            [entity.Id],
            [entity.ProjectId],
            cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await InvalidateMemoryCachesAsync(entity.ProjectId, actor, cancellationToken);
        if (entity.Status == MemoryStatus.Active)
        {
            await EnqueueReindexAsync(new EnqueueReindexRequest(MemoryItemId: entity.Id, ProjectId: entity.ProjectId), cancellationToken);
        }

        return Map(entity);
    }

    public async Task<MemoryDocument> MoveAsync(MemoryMoveRequest request, CancellationToken cancellationToken)
    {
        await EnsureWriteAllowedUnlessServiceAsync("memory_move", cancellationToken);
        var targetProjectId = ProjectContext.Normalize(request.TargetProjectId);
        EnsureWritableProject(targetProjectId, allowSharedLayer: false);
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        EnsureProjectAllowed(actor, targetProjectId, write: true);

        var entity = await LoadMemoryForWriteAsync(request.Id, request.SourceProjectId, actor, cancellationToken);
        EnsureMemoryWritable(entity);
        var sourceProjectId = entity.ProjectId;
        if (ProjectContext.Matches(sourceProjectId, targetProjectId))
        {
            return Map(entity);
        }

        var duplicateExists = await dbContext.MemoryItems.AnyAsync(
            x => x.Id != entity.Id &&
                 Memory.Application.ProjectContext.Matches(x.ProjectId, targetProjectId) &&
                 x.OwnerUserId == entity.OwnerUserId &&
                 x.ExternalKey == entity.ExternalKey,
            cancellationToken);
        if (duplicateExists)
        {
            throw new InvalidOperationException(
                $"Project '{targetProjectId}' already contains a memory item with external key '{entity.ExternalKey}'.");
        }

        entity.ProjectId = targetProjectId;
        entity.IsReadOnly = false;
        entity.Version += 1;
        entity.UpdatedAt = clock.UtcNow;

        await AddRevisionAsync(entity, "move", cancellationToken);
        await suggestedActionReconciliationService.ReconcileForMemoriesAsync(
            [entity.Id],
            [sourceProjectId, targetProjectId],
            cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await InvalidateMemoryCachesAsync(sourceProjectId, actor, cancellationToken);
        await InvalidateMemoryCachesAsync(targetProjectId, actor, cancellationToken);
        if (entity.Status == MemoryStatus.Active)
        {
            await EnqueueReindexAsync(new EnqueueReindexRequest(MemoryItemId: entity.Id, ProjectId: targetProjectId), cancellationToken);
        }

        return Map(entity);
    }

    public async Task<MemoryDeleteResult> DeleteAsync(MemoryDeleteRequest request, CancellationToken cancellationToken)
    {
        await EnsureWriteAllowedUnlessServiceAsync("memory_delete", cancellationToken);
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        var entity = await LoadMemoryForWriteAsync(request.Id, request.ProjectId, actor, cancellationToken);
        EnsureMemoryWritable(entity);
        var projectId = entity.ProjectId;

        var links = await dbContext.MemoryLinks
            .Where(x => x.FromId == entity.Id || x.ToId == entity.Id)
            .ToListAsync(cancellationToken);
        if (links.Count > 0)
        {
            dbContext.MemoryLinks.RemoveRange(links);
        }

        dbContext.MemoryItems.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        await InvalidateMemoryCachesAsync(projectId, actor, cancellationToken);
        return new MemoryDeleteResult(request.Id, projectId, Deleted: true);
    }

    public async Task<ProjectCleanupPreviewResult> PreviewProjectCleanupAsync(ProjectCleanupPreviewRequest request, CancellationToken cancellationToken)
    {
        var projectId = ProjectContext.Normalize(request.ProjectId);
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        EnsureProjectAllowed(actor, projectId, write: false);
        var limit = Math.Clamp(request.Limit, 1, 500);

        var query = dbContext.MemoryItems
            .AsNoTracking()
            .Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, projectId))
            .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId));
        if (!request.IncludeArchived)
        {
            query = query.Where(x => x.Status == MemoryStatus.Active);
        }

        var items = await query
            .OrderByDescending(x => x.UpdatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);

        var candidates = items
            .Select(BuildProjectCleanupCandidate)
            .Where(x => x.IsSafeToApply)
            .ToArray();
        return new ProjectCleanupPreviewResult(projectId, items.Count, candidates);
    }

    public async Task<ProjectCleanupApplyResult> ApplyProjectCleanupAsync(ProjectCleanupApplyRequest request, CancellationToken cancellationToken)
    {
        await EnsureWriteAllowedUnlessServiceAsync("project_cleanup_apply", cancellationToken);
        var projectId = ProjectContext.Normalize(request.ProjectId);
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        EnsureProjectAllowed(actor, projectId, write: true);
        var requestedIds = (request.MemoryIds ?? []).Distinct().ToArray();
        if (requestedIds.Length == 0)
        {
            throw new InvalidOperationException("At least one memory id is required.");
        }

        var items = await dbContext.MemoryItems
            .Where(x => requestedIds.Contains(x.Id) && Memory.Application.ProjectContext.Matches(x.ProjectId, projectId))
            .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId))
            .ToListAsync(cancellationToken);
        var itemMap = items.ToDictionary(x => x.Id);
        var applied = new List<Guid>();
        var skipped = new List<Guid>();
        var archivedCount = 0;
        var deletedCount = 0;

        foreach (var id in requestedIds)
        {
            if (!itemMap.TryGetValue(id, out var entity) ||
                entity.IsReadOnly ||
                !BuildProjectCleanupCandidate(entity).IsSafeToApply)
            {
                skipped.Add(id);
                continue;
            }

            if (request.Action == ProjectCleanupAction.Archive)
            {
                if (entity.Status != MemoryStatus.Archived)
                {
                    entity.Status = MemoryStatus.Archived;
                    entity.Version += 1;
                    entity.UpdatedAt = clock.UtcNow;
                    await AddRevisionAsync(entity, "project-cleanup-archive", cancellationToken);
                    archivedCount++;
                }

                applied.Add(id);
                continue;
            }

            var links = await dbContext.MemoryLinks
                .Where(x => x.FromId == entity.Id || x.ToId == entity.Id)
                .ToListAsync(cancellationToken);
            if (links.Count > 0)
            {
                dbContext.MemoryLinks.RemoveRange(links);
            }

            dbContext.MemoryItems.Remove(entity);
            deletedCount++;
            applied.Add(id);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await InvalidateMemoryCachesAsync(projectId, actor, cancellationToken);
        return new ProjectCleanupApplyResult(projectId, request.Action, applied, skipped, archivedCount, deletedCount);
    }

    public async Task<MemoryDocument?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        var entity = await dbContext.MemoryItems
            .Where(x => x.Id == id)
            .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && (actor.IsServiceActor || x.OwnerUserId == actor.UserId)))
            .FirstOrDefaultAsync(cancellationToken);
        if (entity is not null)
        {
            EnsureProjectAllowed(actor, entity.ProjectId, write: false);
        }

        return entity is null ? null : Map(entity);
    }

    public async Task<IReadOnlyList<MemorySearchHit>> SearchAsync(MemorySearchRequest request, CancellationToken cancellationToken)
    {
        using var traffic = CacheMetricsTrafficScope.Begin(
            request.Telemetry?.EntryPoint == "dashboard.memory_graph_index" || CacheMetricsTrafficScope.Current == "graph-background"
                ? "graph-background" : "interactive");
        var stopwatch = Stopwatch.StartNew();
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        var canonicalTag = NormalizeSearchCanonicalTag(request.CanonicalTag);
        if (canonicalTag is not null) ActorAuthorization.EnsureAuthenticatedUser(actor);
        var allowedProjects = ProjectContext.ResolveSearchProjects(request.ProjectId, request.IncludedProjectIds, request.QueryMode, request.UseSummaryLayer);
        EnsureProjectsAllowed(actor, allowedProjects, write: false);
        using var cacheOperation = RedisCacheOperationScope.BeginOrJoin();
        var includeArchived = canonicalTag is null && request.IncludeArchived;
        IReadOnlyList<string> archivedProjects = includeArchived
            ? []
            : await projectInformationService.GetArchivedProjectIdsAsync(allowedProjects, cancellationToken);
        var retrievalProjects = canonicalTag is null
            ? allowedProjects
            : allowedProjects.Except(archivedProjects, ProjectContext.IdentityComparer).ToArray();
        if (canonicalTag is not null && retrievalProjects.Count == 0) return [];

        // Current tag bindings and redirects are consulted on each tagged search.
        // Query embeddings are independent of both the selected tag and its lifecycle.
        var version = canonicalTag is null
            ? await cacheStore.GetVersionStampAsync(allowedProjects, actor, request.UseSummaryLayer, cancellationToken)
            : null;
        var cacheKey = version is null ? null : RedisCacheKeyBuilder.Search(version, request, actor, allowedProjects, embeddingProvider.ModelKey);
        var versionStamp = version?.Value ?? string.Empty;
        var cacheHit = false;
        if (cacheKey is not null)
        {
            var cached = await objectCache.GetAsync<IReadOnlyList<MemorySearchHit>>(cacheKey, "search-final", cancellationToken);
            cacheHit = cached.Hit;
            if (cached.Hit && cached.Value is not null)
            {
                await TryRecordSearchTelemetryAsync(request, cached.Value, cacheHit, stopwatch.Elapsed.TotalMilliseconds, true, string.Empty, "final", "search", versionStamp, null, cancellationToken);
                return cached.Value;
            }
        }

        try
        {
            cacheMetrics?.Record(CacheMetricKinds.OriginSearch, CacheMetricOutcome.Observation);
            var searchScope = new MemorySearchScope(retrievalProjects, canonicalTag);
            var keywordHits = await searchStore.SearchKeywordChunksAsync(request.Query, request.Limit * 4, searchScope, cancellationToken);
            var semanticHits = await SearchSemanticHitsAsync(request.Query, request.Limit * 4, version, actor, retrievalProjects, searchScope, cancellationToken);

            var itemIds = keywordHits.Select(x => x.MemoryId).Concat(semanticHits.Select(x => x.MemoryId)).Distinct().ToArray();
            var candidates = dbContext.MemoryItems
                .Where(x => itemIds.Contains(x.Id))
                .Where(x => Memory.Application.ProjectContext.IdentityKeys(retrievalProjects).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)))
                .Where(x => archivedProjects.Count == 0 || !Memory.Application.ProjectContext.IdentityKeys(archivedProjects).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)))
                .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && (actor.IsServiceActor || x.OwnerUserId == actor.UserId)));
            if (canonicalTag is not null)
                candidates = candidates.Where(x => x.Status == MemoryStatus.Active && x.AuthorityState == MemoryAuthorityState.Current &&
                    !x.IsReadOnly && x.Scope != MemoryScope.User && x.MemoryType != MemoryType.Preference &&
                    x.ExternalKey != DurableMemoryGovernancePolicy.ProjectInformationExternalKey);
            var items = await candidates.ToDictionaryAsync(x => x.Id, cancellationToken);
            var merged = HybridSearchComposer.Compose(keywordHits, semanticHits, items, request.Limit, includeArchived);
            var diagnostics = SearchDiagnostics.From(keywordHits, semanticHits, itemIds.Length, items.Count);

            if (cacheKey is not null)
                await objectCache.SetAsync(cacheKey, "search-final", merged, cachePolicy.SearchTtl, cancellationToken);
            await TryRecordSearchTelemetryAsync(request, merged, cacheHit, stopwatch.Elapsed.TotalMilliseconds, true, string.Empty, "origin", "search", versionStamp, diagnostics, cancellationToken);
            return merged;
        }
        catch (Exception ex)
        {
            await TryRecordSearchTelemetryAsync(request, [], cacheHit, stopwatch.Elapsed.TotalMilliseconds, false, ex.Message, "origin", "search", versionStamp, null, cancellationToken);
            throw;
        }
    }

    private static string? NormalizeSearchCanonicalTag(string? canonicalTag)
    {
        if (canonicalTag is null) return null;
        if (canonicalTag.Length is 0 or > 100 || canonicalTag.Any(char.IsControl))
            throw new ArgumentException("Provide one valid canonical tag name or alias.", nameof(MemorySearchRequest.CanonicalTag));
        var term = CanonicalTagResolver.NormalizeTag(canonicalTag);
        if (term.Length is 0 or > 100)
            throw new ArgumentException("Provide one valid canonical tag name or alias.", nameof(MemorySearchRequest.CanonicalTag));
        return term;
    }

    public async Task<WorkingContextResult> BuildWorkingContextAsync(WorkingContextRequest request, CancellationToken cancellationToken)
    {
        using var traffic = CacheMetricsTrafficScope.Begin("interactive");
        var stopwatch = Stopwatch.StartNew();
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        var maintenance = await maintenanceCoordinator.GetStatusAsync(cancellationToken);
        if (maintenance.Phase != MaintenancePhase.Running)
        {
            var heartbeat = await maintenanceCoordinator.HeartbeatLeaseAsync(
                new MaintenanceLeaseHeartbeatRequest(
                    AgentId: string.IsNullOrWhiteSpace(actor.Username) ? "mcp-agent" : actor.Username,
                    ProjectId: request.ProjectId,
                    ActivityKind: "build_working_context",
                    TtlSeconds: 120),
                cancellationToken);
            maintenance = heartbeat.Maintenance;
        }

        var allowedProjects = ProjectContext.ResolveSearchProjects(request.ProjectId, request.IncludedProjectIds, request.QueryMode, request.UseSummaryLayer);
        EnsureProjectsAllowed(actor, allowedProjects, write: false);
        // SummaryOnly still includes primary-project metadata and logs in the final context.
        // Authorize and version that dependency before consulting a cached result.
        EnsureProjectAllowed(actor, ProjectContext.Normalize(request.ProjectId), write: false);
        using var cacheOperation = RedisCacheOperationScope.BeginOrJoin();
        var contextProjects = allowedProjects.Append(ProjectContext.Normalize(request.ProjectId))
            .Distinct(ProjectContext.IdentityComparer).ToArray();
        var version = await cacheStore.GetVersionStampAsync(contextProjects, actor, request.UseSummaryLayer, cancellationToken);
        var cacheKey = RedisCacheKeyBuilder.WorkingContext(version, request, actor, allowedProjects, embeddingProvider.ModelKey);
        var cached = await objectCache.GetAsync<WorkingContextResult>(cacheKey, "working-context-final", cancellationToken);
        var cacheHit = cached.Hit;
        if (cached.Hit && cached.Value is not null)
        {
            var cachedResult = cached.Value with { Maintenance = maintenance };
            await TryRecordWorkingContextTelemetryAsync(request, [], cachedResult, cacheHit, false, stopwatch.Elapsed.TotalMilliseconds, true, string.Empty, "final", "working-context", version.Value, cancellationToken);
            return cachedResult;
        }

        IReadOnlyList<MemorySearchHit> hits = [];
        var usedFallback = false;
        try
        {
            cacheMetrics?.Record(CacheMetricKinds.OriginContext, CacheMetricOutcome.Observation);
            hits = await SearchAsync(
                new MemorySearchRequest(
                    request.Query,
                    request.Limit * 3,
                    false,
                    request.ProjectId,
                    request.IncludedProjectIds,
                    request.QueryMode,
                    request.UseSummaryLayer,
                    new RetrievalTelemetryContext("build_working_context.search", "internal", "working context seed search", false)),
                cancellationToken);
            if (hits.Count == 0)
            {
                var archivedProjects = await projectInformationService.GetArchivedProjectIdsAsync(allowedProjects, cancellationToken);
                hits = await LoadFallbackWorkingContextHitsAsync(actor, allowedProjects, archivedProjects, request.Limit * 3, cancellationToken);
                usedFallback = hits.Count > 0;
            }

            IReadOnlyList<LogEntryResult> recentLogs = [];
            if (actor.IsAdmin || actor.HasScope(SecurityScopes.LogsRead))
            {
                var logService = new LogQueryService(dbContext, actorAccessor);
                recentLogs = await logService.SearchAsync(
                    new LogQueryRequest(Query: request.Query, Limit: request.RecentLogLimit, ProjectId: request.ProjectId),
                    cancellationToken);
            }

            var userPreferenceSearch = await SearchUserPreferencesAsync(request.Query, 3, cancellationToken);
            var projectInformation = await projectInformationService.GetAsync(request.ProjectId, cancellationToken);

            var facts = MapContext(hits.Where(x => x.MemoryType == MemoryType.Fact).Take(request.Limit));
            var decisions = MapContext(hits.Where(x => x.MemoryType == MemoryType.Decision).Take(request.Limit));
            var episodes = MapContext(hits.Where(x => x.MemoryType == MemoryType.Episode).Take(request.Limit));
            var artifacts = MapContext(hits.Where(x => x.MemoryType is MemoryType.Artifact or MemoryType.Summary).Take(request.Limit));
            var suggestedTests = recentLogs.Where(x => x.Level is "Error" or "Warning")
                .Select(x => $"Verify service '{x.ServiceName}' around trace '{x.TraceId}'.")
                .Distinct()
                .Take(request.Limit)
                .ToArray();
            var citations = hits.Take(request.Limit * 2)
                .Select(x => new WorkingContextCitation(x.MemoryId, null, x.SourceRef, x.Excerpt, x.ProjectId))
                .Concat(userPreferenceSearch.Citations)
                .ToArray();

            var result = new WorkingContextResult(
                facts,
                decisions,
                episodes,
                artifacts,
                recentLogs,
                userPreferenceSearch.Preferences,
                suggestedTests,
                citations,
                ProjectInformation: projectInformation);
            result = result with { SavingsEstimate = await BuildContextSavingsEstimateAsync(hits, result, cancellationToken) };
            await objectCache.SetAsync(cacheKey, "working-context-final", result, cachePolicy.WorkingContextTtl, cancellationToken);
            var resultWithMaintenance = result with { Maintenance = maintenance };
            await TryRecordWorkingContextTelemetryAsync(request, hits, resultWithMaintenance, cacheHit, usedFallback, stopwatch.Elapsed.TotalMilliseconds, true, string.Empty, "origin", "working-context", version.Value, cancellationToken);
            return resultWithMaintenance;
        }
        catch (Exception ex)
        {
            await TryRecordWorkingContextTelemetryAsync(
                request,
                hits,
                new WorkingContextResult([], [], [], [], [], [], [], []),
                cacheHit,
                usedFallback,
                stopwatch.Elapsed.TotalMilliseconds,
                false,
                ex.Message,
                "origin",
                "working-context",
                version.Value,
                cancellationToken);
            throw;
        }
    }

    private async Task<IReadOnlyList<MemorySearchHit>> LoadFallbackWorkingContextHitsAsync(
        ContextHubRequestActor actor,
        IReadOnlyList<string> allowedProjects,
        IReadOnlyList<string> archivedProjects,
        int limit,
        CancellationToken cancellationToken)
    {
        if (allowedProjects.Count == 0 || limit < 1)
        {
            return [];
        }

        var items = await dbContext.MemoryItems
            .AsNoTracking()
            .Where(x => Memory.Application.ProjectContext.IdentityKeys(allowedProjects).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)))
            .Where(x => archivedProjects.Count == 0 || !Memory.Application.ProjectContext.IdentityKeys(archivedProjects).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)))
            .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && (actor.IsServiceActor || x.OwnerUserId == actor.UserId)))
            .Where(x => x.Status != MemoryStatus.Archived)
            .OrderByDescending(x => x.Importance)
            .ThenByDescending(x => x.UpdatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);

        var candidates = items
            .Select(item => new AuthorityAwareRetrievalReranker.RetrievalCandidate(
                item,
                decimal.Round((item.Importance + item.Confidence) / 2m, 4),
                BuildFallbackExcerpt(item)))
            .ToArray();

        return AuthorityAwareRetrievalReranker.Rerank(candidates, limit)
            .Select(candidate => new MemorySearchHit(
                candidate.Item.Id,
                candidate.Item.Title,
                candidate.Item.MemoryType,
                candidate.Item.Scope,
                candidate.Score,
                candidate.Excerpt,
                candidate.Item.SourceType,
                candidate.Item.SourceRef,
                candidate.Item.Tags,
                candidate.Item.ProjectId,
                ContextSavingsEstimator.EstimateTextTokens(candidate.Item.Content)))
            .ToArray();
    }

    private static string BuildFallbackExcerpt(MemoryItem item)
    {
        var excerpt = !string.IsNullOrWhiteSpace(item.Summary)
            ? item.Summary
            : item.Content;
        if (string.IsNullOrWhiteSpace(excerpt))
        {
            return item.Title;
        }

        const int maxLength = 220;
        excerpt = excerpt.Trim();
        return excerpt.Length <= maxLength ? excerpt : $"{excerpt[..maxLength]}…";
    }

    private async Task<ContextSavingsEstimateResult> BuildContextSavingsEstimateAsync(
        IReadOnlyList<MemorySearchHit> hits,
        WorkingContextResult result,
        CancellationToken cancellationToken)
    {
        var approximate = ContextSavingsEstimator.Estimate(hits, result);
        var distinctHitIds = hits
            .Select(hit => hit.MemoryId)
            .Distinct()
            .ToArray();
        if (distinctHitIds.Length == 0)
        {
            return approximate;
        }

        var sourceTexts = await dbContext.MemoryItems
            .AsNoTracking()
            .Where(item => distinctHitIds.Contains(item.Id))
            .Select(item => item.Content)
            .ToListAsync(cancellationToken);
        var returnedTexts = BuildReturnedContextTokenTexts(result);
        if (sourceTexts.Count == 0 && returnedTexts.Count == 0)
        {
            return approximate;
        }

        var requests = sourceTexts
            .Concat(returnedTexts)
            .Select(text => new TokenCountRequest(text))
            .ToArray();
        var counts = await tokenCountingService.CountAsync(requests, cancellationToken);
        var sourceCounts = counts.Take(sourceTexts.Count).ToArray();
        var returnedCounts = counts.Skip(sourceTexts.Count).ToArray();
        var exactSourceCount = sourceCounts.Count(count => count.ExactAvailable && count.ExactTokens.HasValue);
        var exactCoveragePercent = distinctHitIds.Length > 0
            ? exactSourceCount / (double)distinctHitIds.Length * 100d
            : 0d;

        var exactBaseline = exactSourceCount > 0
            ? sourceCounts.Where(count => count.ExactAvailable && count.ExactTokens.HasValue).Sum(count => count.ExactTokens!.Value)
            : (int?)null;
        var exactReturnedAvailable = returnedCounts.Length == 0 ||
                                     returnedCounts.All(count => count.ExactAvailable && count.ExactTokens.HasValue);
        var exactReturned = exactReturnedAvailable
            ? returnedCounts.Sum(count => count.ExactTokens ?? 0)
            : (int?)null;
        var exactSaved = exactBaseline.HasValue && exactReturned.HasValue
            ? exactBaseline.Value - exactReturned.Value
            : (int?)null;
        var useExactAsPrimary = exactBaseline.HasValue &&
                                exactReturned.HasValue &&
                                exactCoveragePercent >= 80d;
        var primaryBaseline = useExactAsPrimary ? exactBaseline!.Value : approximate.BaselineTokenEstimate;
        var primaryReturned = useExactAsPrimary ? exactReturned!.Value : approximate.ReturnedTokenEstimate;
        var primarySaved = useExactAsPrimary ? exactSaved!.Value : approximate.EstimatedSavedTokens;
        var primarySavingPercent = primaryBaseline > 0
            ? primarySaved / (double)primaryBaseline * 100d
            : 0d;
        var countingMode = useExactAsPrimary
            ? TokenCountingModes.Exact
            : exactCoveragePercent > 0d
                ? TokenCountingModes.Mixed
                : TokenCountingModes.Approximate;

        return approximate with
        {
            BaselineTokenEstimate = primaryBaseline,
            ReturnedTokenEstimate = primaryReturned,
            EstimatedSavedTokens = primarySaved,
            EstimatedSavingPercent = Math.Round(primarySavingPercent, 2),
            Confidence = useExactAsPrimary
                ? ContextSavingsEstimator.ResolveConfidence(exactCoveragePercent)
                : approximate.Confidence,
            SourceCoveragePercent = useExactAsPrimary
                ? Math.Round(exactCoveragePercent, 2)
                : approximate.SourceCoveragePercent,
            ExactBaselineTokens = exactBaseline,
            ExactReturnedTokens = exactReturned,
            ExactSavedTokens = exactSaved,
            ExactCoveragePercent = Math.Round(exactCoveragePercent, 2),
            TokenCountingMode = countingMode
        };
    }

    private static IReadOnlyList<string> BuildReturnedContextTokenTexts(WorkingContextResult result)
    {
        var texts = new List<string>();
        AddSections(result.Facts, texts);
        AddSections(result.Decisions, texts);
        AddSections(result.Episodes, texts);
        AddSections(result.Artifacts, texts);
        texts.AddRange(result.RecentLogs.Select(log => $"{log.Message}\n{log.Exception}".Trim()));
        texts.AddRange(result.UserPreferences.Select(preference => $"{preference.Key}\n{preference.Content}\n{preference.Rationale}".Trim()));
        texts.AddRange(result.SuggestedTests);
        texts.AddRange(result.Citations.Select(citation => $"{citation.SourceRef}\n{citation.Excerpt}".Trim()));
        return texts.Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
    }

    private static void AddSections(IEnumerable<WorkingContextSection> sections, List<string> texts)
        => texts.AddRange(sections.Select(section => $"{section.Title}\n{section.Summary}\n{section.Excerpt}".Trim()));

    private async Task<IReadOnlyList<ChunkSearchHit>> SearchSemanticHitsAsync(
        string query,
        int limit,
        CacheVersionStamp? version,
        ContextHubRequestActor actor,
        IReadOnlyList<string> allowedProjects,
        MemorySearchScope searchScope,
        CancellationToken cancellationToken)
    {
        var cacheKey = version is null ? null : RedisCacheKeyBuilder.SemanticHits(version, embeddingProvider.ModelKey, query, limit, actor, allowedProjects);
        if (cacheKey is not null)
        {
            var cached = await objectCache.GetAsync<IReadOnlyList<CachedChunkSearchHit>>(cacheKey, "semantic-hits", cancellationToken);
            if (cached.Hit && cached.Value is not null)
                return cached.Value.Select(x => x.ToSearchHit()).ToArray();
        }

        var queryVector = await EmbedQueryAsync(query, cancellationToken);
        cacheMetrics?.Record(CacheMetricKinds.OriginSemantic, CacheMetricOutcome.Observation);
        var semanticHits = await searchStore.SearchVectorChunksAsync(queryVector, limit, searchScope, cancellationToken);
        if (cacheKey is not null)
            await objectCache.SetAsync(cacheKey, "semantic-hits", semanticHits.Select(x => x.ToCached()).ToArray(), cachePolicy.SemanticHitTtl, cancellationToken);
        return semanticHits;
    }

    private async Task<EmbeddingVector> EmbedQueryAsync(string query, CancellationToken cancellationToken)
    {
        var cacheKey = RedisCacheKeyBuilder.Embedding(embeddingProvider.ModelKey, EmbeddingPurpose.Query, query);
        var cached = await objectCache.GetAsync<EmbeddingVector>(cacheKey, "embedding-query", cancellationToken);
        if (cached.Hit && cached.Value is not null)
        {
            return cached.Value;
        }

        cacheMetrics?.Record(CacheMetricKinds.OriginEmbedding, CacheMetricOutcome.Observation);
        var vector = await embeddingProvider.EmbedAsync(query, EmbeddingPurpose.Query, cancellationToken);
        await objectCache.SetAsync(cacheKey, "embedding-query", vector, cachePolicy.EmbeddingTtl, cancellationToken);
        return vector;
    }

    private async Task TryRecordSearchTelemetryAsync(
        MemorySearchRequest request,
        IReadOnlyList<MemorySearchHit> hits,
        bool cacheHit,
        double durationMs,
        bool success,
        string error,
        string cacheLayer,
        string cacheKeyKind,
        string versionStamp,
        SearchDiagnostics? diagnostics,
        CancellationToken cancellationToken)
    {
        if (request.Telemetry?.Enabled == false)
        {
            return;
        }

        var context = request.Telemetry ?? new RetrievalTelemetryContext("memory.search", "internal", "memory search");
        var purpose = string.IsNullOrWhiteSpace(context.Purpose) ? "memory search" : context.Purpose!;
        var hitSnapshots = context.DetailLevel == RetrievalTelemetryDetailLevel.SummaryOnly
            ? Array.Empty<RetrievalTelemetryHitWriteRequest>()
            : hits
                .Take(Math.Min(request.Limit, 10))
                .Select((hit, index) => new RetrievalTelemetryHitWriteRequest(
                    index + 1,
                    hit.MemoryId,
                    hit.Title,
                    hit.MemoryType.ToString(),
                    hit.SourceType,
                    hit.SourceRef,
                    hit.Score,
                    hit.Excerpt,
                    hit.ProjectId))
                .ToArray();

        await TryRecordTelemetryAsync(
            new RetrievalTelemetryWriteRequest(
                ProjectContext.Normalize(request.ProjectId),
                context.Channel,
                context.EntryPoint,
                purpose,
                request.Query,
                request.QueryMode.ToString(),
                request.IncludedProjectIds ?? [],
                request.UseSummaryLayer,
                request.Limit,
                cacheHit,
                hits.Count,
                durationMs,
                success,
                error,
                BuildCacheTelemetryMetadata(cacheLayer, cacheKeyKind, versionStamp, diagnostics),
                GetTraceId(),
                GetRequestId(),
                hitSnapshots),
            cancellationToken);
    }

    private async Task TryRecordWorkingContextTelemetryAsync(
        WorkingContextRequest request,
        IReadOnlyList<MemorySearchHit> hits,
        WorkingContextResult result,
        bool cacheHit,
        bool usedFallback,
        double durationMs,
        bool success,
        string error,
        string cacheLayer,
        string cacheKeyKind,
        string versionStamp,
        CancellationToken cancellationToken)
    {
        if (request.Telemetry?.Enabled == false)
        {
            return;
        }

        var context = request.Telemetry ?? new RetrievalTelemetryContext("build_working_context", "internal", "working context bootstrap");
        var purpose = string.IsNullOrWhiteSpace(context.Purpose) ? "working context bootstrap" : context.Purpose!;
        var metadataJson = JsonSerializer.Serialize(new
        {
            request.RecentLogLimit,
            usedFallback,
            detailLevel = context.DetailLevel.ToString(),
            facts = result.Facts.Count,
            decisions = result.Decisions.Count,
            episodes = result.Episodes.Count,
            artifacts = result.Artifacts.Count,
            recentLogs = result.RecentLogs.Count,
            userPreferences = result.UserPreferences.Count,
            suggestedTests = result.SuggestedTests.Count,
            savings = result.SavingsEstimate,
            cacheLayer,
            cacheKeyKind,
            versionStamp
        }, JsonOptions);
        var hitSnapshots = context.DetailLevel == RetrievalTelemetryDetailLevel.SummaryOnly
            ? Array.Empty<RetrievalTelemetryHitWriteRequest>()
            : hits
                .Take(Math.Min(request.Limit * 2, 10))
                .Select((hit, index) => new RetrievalTelemetryHitWriteRequest(
                    index + 1,
                    hit.MemoryId,
                    hit.Title,
                    hit.MemoryType.ToString(),
                    hit.SourceType,
                    hit.SourceRef,
                    hit.Score,
                    hit.Excerpt,
                    hit.ProjectId))
                .ToArray();

        await TryRecordTelemetryAsync(
            new RetrievalTelemetryWriteRequest(
                ProjectContext.Normalize(request.ProjectId),
                context.Channel,
                context.EntryPoint,
                purpose,
                request.Query,
                request.QueryMode.ToString(),
                request.IncludedProjectIds ?? [],
                request.UseSummaryLayer,
                request.Limit,
                cacheHit,
                result.Facts.Count + result.Decisions.Count + result.Episodes.Count + result.Artifacts.Count,
                durationMs,
                success,
                error,
                metadataJson,
                GetTraceId(),
                GetRequestId(),
                hitSnapshots),
            cancellationToken);
    }

    private async Task TryRecordTelemetryAsync(RetrievalTelemetryWriteRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await retrievalTelemetryService.RecordAsync(request, cancellationToken);
        }
        catch
        {
        }
    }

    private static string GetTraceId()
        => Activity.Current?.TraceId.ToString() ?? string.Empty;

    private static string GetRequestId()
        => Activity.Current?.SpanId.ToString() ?? string.Empty;

    public async Task<EnqueueReindexResult> EnqueueReindexAsync(EnqueueReindexRequest request, CancellationToken cancellationToken)
    {
        await EnsureWriteAllowedUnlessServiceAsync("enqueue_reindex", cancellationToken);
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        var modelKey = EmbeddingModelIdentity.RequireConfigured(request.ModelKey, embeddingProvider.ModelKey);
        var projectId = ProjectContext.Normalize(request.ProjectId);
        if (request.MemoryItemId.HasValue)
        {
            var itemProjectId = await dbContext.MemoryItems
                .AsNoTracking()
                .Where(x => x.Id == request.MemoryItemId.Value)
                .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId))
                .Select(x => x.ProjectId)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new UnauthorizedAccessException($"Memory item '{request.MemoryItemId.Value}' is not writable for the current token.");

            EnsureProjectAllowed(actor, itemProjectId, write: true);
            projectId = itemProjectId;
        }
        else
        {
            EnsureProjectAllowed(actor, projectId, write: true);
        }

        var job = new MemoryJob
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = projectId,
            JobType = MemoryJobType.Reindex,
            Status = MemoryJobStatus.Pending,
            PayloadJson = JsonSerializer.Serialize(
                new ReindexJobPayload(modelKey, request.MemoryItemId, projectId),
                JsonOptions),
            CreatedAt = clock.UtcNow
        };

        await jobQueue.EnqueueAsync(job, cancellationToken);

        return new EnqueueReindexResult(job.Id, job.Status);
    }

    public async Task<EnqueueSummaryRefreshResult> EnqueueSummaryRefreshAsync(EnqueueSummaryRefreshRequest request, CancellationToken cancellationToken)
    {
        await EnsureWriteAllowedUnlessServiceAsync("enqueue_summary_refresh", cancellationToken);
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        var rebuildAll = string.IsNullOrWhiteSpace(request.ProjectId);
        var projectId = rebuildAll ? null : ProjectContext.Normalize(request.ProjectId);
        var referenced = rebuildAll
            ? []
            : (request.IncludedProjectIds ?? [])
            .Select(x => ProjectContext.Normalize(x))
            .Where(x => !ProjectContext.IsShared(x) && !ProjectContext.IsUser(x))
            .Distinct(ProjectContext.IdentityComparer)
            .ToArray();

        var job = new MemoryJob
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = rebuildAll ? ProjectContext.SharedProjectId : projectId!,
            JobType = MemoryJobType.RefreshSummary,
            Status = MemoryJobStatus.Pending,
            PayloadJson = JsonSerializer.Serialize(new SummaryRefreshJobPayload(projectId, referenced, rebuildAll), JsonOptions),
            CreatedAt = clock.UtcNow
        };

        await jobQueue.EnqueueAsync(job, cancellationToken);

        return new EnqueueSummaryRefreshResult(job.Id, job.Status);
    }

    private async Task EnqueuePendingSummaryRefreshIfNeededAsync(string projectId, CancellationToken cancellationToken)
    {
        var normalizedProjectId = ProjectContext.Normalize(projectId);
        if (ProjectContext.IsShared(normalizedProjectId) || ProjectContext.IsUser(normalizedProjectId))
        {
            return;
        }

        var hasPending = await dbContext.MemoryJobs.AnyAsync(
            x => Memory.Application.ProjectContext.Matches(x.ProjectId, normalizedProjectId) &&
                 x.JobType == MemoryJobType.RefreshSummary &&
                 x.Status == MemoryJobStatus.Pending,
            cancellationToken);

        if (hasPending)
        {
            return;
        }

        await EnqueueSummaryRefreshAsync(new EnqueueSummaryRefreshRequest(normalizedProjectId), cancellationToken);
    }

    private static bool ShouldAutoRefreshSharedSummary(MemoryType? previousType, MemoryType currentType, bool isReadOnly, string projectId)
    {
        if (isReadOnly || ProjectContext.IsShared(projectId) || ProjectContext.IsUser(projectId))
        {
            return false;
        }

        return IsSharedSummarySourceType(currentType) || (previousType.HasValue && IsSharedSummarySourceType(previousType.Value));
    }

    private static string NormalizeRequiredText(string? value, string fieldName)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidOperationException($"{fieldName} is required.");
        }

        return normalized;
    }

    private static string NormalizeSummary(string? summary, string title, string content)
    {
        var normalized = summary?.Trim();
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            return normalized;
        }

        if (!string.IsNullOrWhiteSpace(content))
        {
            var collapsed = content.ReplaceLineEndings(" ").Trim();
            return collapsed.Length <= 280
                ? collapsed
                : $"{collapsed[..280].TrimEnd()}…";
        }

        return title;
    }

    private static string NormalizeSourceType(string? sourceType)
        => string.IsNullOrWhiteSpace(sourceType)
            ? "document"
            : sourceType.Trim();

    private static string NormalizeSourceRef(string? sourceRef, string externalKey)
        => string.IsNullOrWhiteSpace(sourceRef)
            ? externalKey
            : sourceRef.Trim();

    private static string[] NormalizeTags(IReadOnlyList<string>? tags)
        => tags is null
            ? []
            : tags
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Select(tag => tag.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    private static string NormalizeMetadataJson(string? metadataJson)
        => string.IsNullOrWhiteSpace(metadataJson)
            ? "{}"
            : metadataJson;

    private static bool IsSharedSummarySourceType(MemoryType memoryType)
        => memoryType is MemoryType.Fact or MemoryType.Decision or MemoryType.Artifact;

    private static bool IsUserPreference(MemoryScope scope, MemoryType memoryType)
        => scope == MemoryScope.User && memoryType == MemoryType.Preference;

    private Task EnsureWriteAllowedUnlessServiceAsync(string operation, CancellationToken cancellationToken)
        => actorAccessor.Current.IsServiceActor
            ? Task.CompletedTask
            : maintenanceCoordinator.EnsureWriteAllowedAsync(operation, cancellationToken);

    private static void EnsureProjectsAllowed(ContextHubRequestActor actor, IReadOnlyList<string> projectIds, bool write)
    {
        foreach (var projectId in projectIds)
        {
            EnsureProjectAllowed(actor, projectId, write);
        }
    }

    private static string BuildCacheTelemetryMetadata(string cacheLayer, string cacheKeyKind, string versionStamp, SearchDiagnostics? diagnostics = null)
        => JsonSerializer.Serialize(new
        {
            cacheLayer,
            cacheKeyKind,
            versionStamp,
            diagnostics
        }, JsonOptions);

    private static void EnsureProjectAllowed(ContextHubRequestActor actor, string projectId, bool write)
    {
        if (!actor.HasUser)
        {
            return;
        }

        if (ProjectContext.IsShared(projectId) || ProjectContext.IsUser(projectId))
        {
            return;
        }

        if (actor.AllowedProjectIds.Count == 0 ||
            actor.AllowedProjectIds.Any(x => ProjectContext.Matches(x, projectId)))
        {
            return;
        }

        throw new UnauthorizedAccessException(write
            ? $"Project '{projectId}' is not writable for the current token."
            : $"Project '{projectId}' is not readable for the current token.");
    }

    private static void EnsureScopeAllowed(ContextHubRequestActor actor, string scope)
    {
        if (!actor.IsAuthenticated)
        {
            throw new UnauthorizedAccessException("Authentication is required.");
        }

        if (!actor.HasUser && !actor.IsServiceActor)
        {
            throw new UnauthorizedAccessException("Authenticated requests must resolve to a tenant user.");
        }

        if (!actor.HasScope(scope))
        {
            throw new UnauthorizedAccessException($"Scope '{scope}' is required.");
        }
    }

    private static string ActorCacheKey(ContextHubRequestActor actor)
        => actor.HasUser ? $"{actor.TenantId}:{actor.UserId}" : "unrestricted";

    public async Task<JobResult?> GetJobAsync(Guid id, CancellationToken cancellationToken)
    {
        var job = await dbContext.MemoryJobs
            .ForActor(actorAccessor.Current)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        return job is null ? null : Map(job);
    }

    public async Task<MemoryDocument> PromoteLogSliceAsync(PromoteLogSliceRequest request, CancellationToken cancellationToken)
    {
        await EnsureWriteAllowedUnlessServiceAsync("promote_log_slice", cancellationToken);
        var projectId = ProjectContext.Normalize(request.ProjectId);
        var logService = new LogQueryService(dbContext, actorAccessor);
        var logs = await logService.SearchAsync(
            new LogQueryRequest(
                Query: request.Query,
                ServiceName: request.ServiceName,
                TraceId: request.TraceId,
                From: request.From,
                To: request.To,
                Limit: 100,
                ProjectId: projectId),
            cancellationToken);

        if (logs.Any(ContainsSensitiveLogMaterial))
        {
            throw new InvalidOperationException("The selected log slice contains security-sensitive material and cannot be promoted to ordinary durable memory. Use the secure redaction/removal workflow.");
        }

        var content = string.Join(Environment.NewLine, logs.Select(x => $"[{x.CreatedAt:O}] {x.ServiceName} {x.Level}: {x.Message} {x.Exception}".Trim()));
        var upsert = new MemoryUpsertRequest(
            ExternalKey: $"log-promoted:{Sha(projectId + request.Title + content)}",
            Scope: MemoryScope.Project,
            MemoryType: MemoryType.Episode,
            Title: request.Title,
            Content: content,
            Summary: logs.FirstOrDefault()?.Message ?? request.Title,
            SourceType: "runtime-log",
            SourceRef: request.TraceId ?? request.ServiceName ?? "runtime-log",
            Tags: request.Tags ?? ["runtime-log"],
            Importance: 0.7m,
            Confidence: 0.8m,
            ProjectId: projectId);

        return await UpsertAsync(upsert, cancellationToken);
    }

    private static bool ContainsSensitiveLogMaterial(LogEntryResult entry)
    {
        var text = $"{entry.Message}\n{entry.Exception}\n{entry.PayloadJson}";
        return text.Contains("private key", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("token=", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("authorization:", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<UserPreferenceResult> UpsertUserPreferenceAsync(UserPreferenceUpsertRequest request, CancellationToken cancellationToken)
    {
        await EnsureWriteAllowedUnlessServiceAsync("user_preference_upsert", cancellationToken);
        var upsertRequest = new MemoryUpsertRequest(
            ExternalKey: $"user-preference:{NormalizePreferenceKey(request.Key)}",
            Scope: MemoryScope.User,
            MemoryType: MemoryType.Preference,
            Title: request.Title,
            Content: request.Content,
            Summary: request.Rationale,
            SourceType: "user-preference",
            SourceRef: request.Key.Trim(),
            Tags: BuildPreferenceTags(request),
            Importance: request.Importance,
            Confidence: request.Confidence,
            MetadataJson: UserPreferenceMetadataSerializer.Serialize(request.Kind, request.Rationale),
            ProjectId: ProjectContext.UserProjectId);

        var document = await UpsertAsync(upsertRequest, cancellationToken);
        return await GetUserPreferenceRequiredAsync(document.Id, cancellationToken);
    }

    public async Task<IReadOnlyList<UserPreferenceResult>> ListUserPreferencesAsync(UserPreferenceListRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.PreferencesRead);
        var items = await dbContext.MemoryItems
            .Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, ProjectContext.UserProjectId))
            .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId))
            .Where(x => x.Scope == MemoryScope.User && x.MemoryType == MemoryType.Preference)
            .Where(x => request.IncludeArchived || x.Status == MemoryStatus.Active)
            .OrderByDescending(x => x.Importance)
            .ThenByDescending(x => x.Confidence)
            .ThenByDescending(x => x.UpdatedAt)
            .Take(Math.Max((Math.Max(0, request.Offset) + request.Limit) * 4, 32))
            .ToListAsync(cancellationToken);

        return items
            .Select(MapUserPreference)
            .Where(x => !request.Kind.HasValue || x.Kind == request.Kind.Value)
            .Skip(Math.Max(0, request.Offset))
            .Take(request.Limit)
            .ToArray();
    }

    public async Task<UserPreferenceResult> ArchiveUserPreferenceAsync(UserPreferenceArchiveRequest request, CancellationToken cancellationToken)
    {
        await EnsureWriteAllowedUnlessServiceAsync("user_preference_archive", cancellationToken);
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.PreferencesWrite);
        var entity = await dbContext.MemoryItems
            .FirstOrDefaultAsync(
                x => x.Id == request.Id &&
                     Memory.Application.ProjectContext.Matches(x.ProjectId, ProjectContext.UserProjectId) &&
                     (!actor.HasUser || (x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)) &&
                     x.Scope == MemoryScope.User &&
                     x.MemoryType == MemoryType.Preference,
                cancellationToken)
            ?? throw new InvalidOperationException($"User preference '{request.Id}' was not found.");

        entity.Status = request.Archived ? MemoryStatus.Archived : MemoryStatus.Active;
        entity.Version += 1;
        entity.UpdatedAt = clock.UtcNow;
        await dbContext.MemoryItemRevisions.AddAsync(new MemoryItemRevision
        {
            MemoryItemId = entity.Id,
            Version = entity.Version,
            Title = entity.Title,
            Content = entity.Content,
            Summary = entity.Summary,
            MetadataJson = entity.MetadataJson,
            ChangedBy = request.Archived ? "archive" : "restore",
            CreatedAt = clock.UtcNow
        }, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);
        await InvalidateMemoryCachesAsync(ProjectContext.UserProjectId, actor, cancellationToken);
        return MapUserPreference(entity);
    }

    private async Task InvalidateMemoryCachesAsync(string projectId, ContextHubRequestActor actor, CancellationToken cancellationToken)
    {
        var normalizedProjectId = ProjectContext.Normalize(projectId);
        if (ProjectContext.IsShared(normalizedProjectId))
        {
            await cacheStore.IncrementSharedAsync(cancellationToken);
            return;
        }

        if (ProjectContext.IsUser(normalizedProjectId))
        {
            await cacheStore.IncrementUserAsync(actor, cancellationToken);
            return;
        }

        await cacheStore.IncrementProjectAsync(normalizedProjectId, cancellationToken);
    }

    private async Task<MemoryItem> LoadMemoryForWriteAsync(
        Guid id,
        string? projectId,
        ContextHubRequestActor actor,
        CancellationToken cancellationToken)
    {
        var normalizedProjectId = projectId == null ? null : ProjectContext.Normalize(projectId);
        var entity = await dbContext.MemoryItems
            .Where(x => x.Id == id && (normalizedProjectId == null || Memory.Application.ProjectContext.Matches(x.ProjectId, normalizedProjectId)))
            .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId))
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException($"Memory item '{id}' was not found.");

        EnsureProjectAllowed(actor, entity.ProjectId, write: true);
        return entity;
    }

    private static ProjectCleanupCandidate BuildProjectCleanupCandidate(MemoryItem entity)
    {
        var isTombstone = IsTombstoneMemory(entity);
        var isArchived = entity.Status == MemoryStatus.Archived;
        var isLowValue = entity.Importance <= 0.1m && entity.Confidence <= 0.3m;
        var safe = !entity.IsReadOnly && (isArchived || isTombstone || isLowValue);
        var recommendedAction = isTombstone || isArchived ? "delete" : "archive";
        var rationale = isTombstone
            ? "Memory is marked as migrated or removed tombstone."
            : isArchived
                ? "Memory is already archived."
                : "Memory has low importance and confidence scores.";

        return new ProjectCleanupCandidate(
            entity.Id,
            entity.Title,
            entity.MemoryType,
            entity.Status,
            entity.Tags,
            entity.Importance,
            entity.Confidence,
            recommendedAction,
            rationale,
            safe);
    }

    private static bool IsTombstoneMemory(MemoryItem entity)
    {
        if (entity.Title.StartsWith("MIGRATED", StringComparison.OrdinalIgnoreCase) ||
            entity.Title.StartsWith("REMOVED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (entity.Tags.Any(tag =>
                string.Equals(tag, "source-cleared", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "cleanup", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "migrated", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "removed", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return MetadataContainsTombstoneMarker(entity.MetadataJson);
    }

    private static bool MetadataContainsTombstoneMarker(string metadataJson)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(metadataJson) ? "{}" : metadataJson);
            return JsonContainsTombstoneMarker(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool JsonContainsTombstoneMarker(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (IsTombstoneText(property.Name) || JsonContainsTombstoneMarker(property.Value))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (JsonContainsTombstoneMarker(item))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.String:
                return IsTombstoneText(element.GetString());
            default:
                return false;
        }
    }

    private static bool IsTombstoneText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Contains("source-cleared", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("migrated", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("removed", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("cleanup", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<UserPreferenceSearchResult> SearchUserPreferencesAsync(string query, int limit, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        EnsureScopeAllowed(actor, SecurityScopes.PreferencesRead);
        var searchScope = new MemorySearchScope([ProjectContext.UserProjectId]);
        var keywordHits = await searchStore.SearchKeywordChunksAsync(query, limit * 4, searchScope, cancellationToken);
        var queryVector = await EmbedQueryAsync(query, cancellationToken);
        var semanticHits = await searchStore.SearchVectorChunksAsync(queryVector, limit * 4, searchScope, cancellationToken);

        var itemIds = keywordHits.Select(x => x.MemoryId).Concat(semanticHits.Select(x => x.MemoryId)).Distinct().ToArray();
        var items = await dbContext.MemoryItems
            .Where(x => itemIds.Contains(x.Id))
            .Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, ProjectContext.UserProjectId))
            .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId))
            .Where(x => x.Scope == MemoryScope.User && x.MemoryType == MemoryType.Preference && x.Status == MemoryStatus.Active)
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        var hits = HybridSearchComposer.Compose(keywordHits, semanticHits, items, limit, includeArchived: false);
        if (hits.Count > 0)
        {
            return new UserPreferenceSearchResult(
                hits.Select(x => MapUserPreference(items[x.MemoryId])).ToArray(),
                hits.Select(x => new WorkingContextCitation(x.MemoryId, null, x.SourceRef, x.Excerpt, x.ProjectId)).ToArray());
        }

        var fallback = await dbContext.MemoryItems
            .Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, ProjectContext.UserProjectId))
            .Where(x => !actor.HasUser || (x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId))
            .Where(x => x.Scope == MemoryScope.User && x.MemoryType == MemoryType.Preference && x.Status == MemoryStatus.Active)
            .OrderByDescending(x => x.Importance)
            .ThenByDescending(x => x.Confidence)
            .ThenByDescending(x => x.UpdatedAt)
            .Take(limit * 4)
            .ToListAsync(cancellationToken);
        var rankedFallback = AuthorityAwareRetrievalReranker.Rerank(
            fallback.Select(item => new AuthorityAwareRetrievalReranker.RetrievalCandidate(
                    item,
                    decimal.Round((item.Importance + item.Confidence) / 2m, 4),
                    item.Summary))
                .ToArray(),
            limit);

        return new UserPreferenceSearchResult(
            rankedFallback.Select(x => MapUserPreference(x.Item)).ToArray(),
            rankedFallback.Select(x => new WorkingContextCitation(
                x.Item.Id,
                null,
                x.Item.SourceRef,
                x.Excerpt,
                x.Item.ProjectId)).ToArray());
    }

    private async Task ReplaceChunksAsync(MemoryItem entity, string content, CancellationToken cancellationToken)
    {
        var existingChunks = await dbContext.MemoryItemChunks
            .Where(x => x.MemoryItemId == entity.Id)
            .ToListAsync(cancellationToken);

        if (existingChunks.Count > 0)
        {
            dbContext.MemoryItemChunks.RemoveRange(existingChunks);
        }

        var chunks = chunkingService.Chunk(entity.MemoryType, entity.SourceType, content);
        var createdAt = clock.UtcNow;
        var chunkEntities = new List<MemoryItemChunk>(chunks.Count);
        foreach (var draft in chunks)
        {
            chunkEntities.Add(new MemoryItemChunk
            {
                MemoryItemId = entity.Id,
                ChunkKind = draft.Kind,
                ChunkIndex = draft.Index,
                ChunkText = draft.Text,
                MetadataJson = draft.MetadataJson,
                CreatedAt = createdAt
            });
        }

        if (chunkEntities.Count > 0)
        {
            await dbContext.MemoryItemChunks.AddRangeAsync(chunkEntities, cancellationToken);
        }
    }

    private async Task AddRevisionAsync(MemoryItem entity, string changedBy, CancellationToken cancellationToken)
    {
        await dbContext.MemoryItemRevisions.AddAsync(new MemoryItemRevision
        {
            MemoryItemId = entity.Id,
            Version = entity.Version,
            Title = entity.Title,
            Content = entity.Content,
            Summary = entity.Summary,
            MetadataJson = entity.MetadataJson,
            ChangedBy = changedBy,
            CreatedAt = clock.UtcNow
        }, cancellationToken);
    }

    private static string Sha(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static string NormalizePreferenceKey(string key)
        => key.Trim().ToLowerInvariant();

    private static string[] BuildPreferenceTags(UserPreferenceUpsertRequest request)
        => (request.Tags ?? [])
            .Append("user-preference")
            .Append(request.Kind.ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private async Task<UserPreferenceResult> GetUserPreferenceRequiredAsync(Guid id, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var entity = await dbContext.MemoryItems
            .FirstOrDefaultAsync(
                x => x.Id == id &&
                     Memory.Application.ProjectContext.Matches(x.ProjectId, ProjectContext.UserProjectId) &&
                     (!actor.HasUser || (x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)) &&
                     x.Scope == MemoryScope.User &&
                     x.MemoryType == MemoryType.Preference,
                cancellationToken)
            ?? throw new InvalidOperationException($"User preference '{id}' was not found.");

        return MapUserPreference(entity);
    }

    private static string ResolveDefaultProjectId(MemoryScope scope, MemoryType memoryType)
        => scope == MemoryScope.User && memoryType == MemoryType.Preference
            ? ProjectContext.UserProjectId
            : ProjectContext.DefaultProjectId;

    private static bool IsSummaryWrite(MemoryUpsertRequest request)
        => ProjectContext.IsShared(request.ProjectId) && request.MemoryType == MemoryType.Summary;

    private static void EnsureWritableProject(string projectId, bool allowSharedLayer)
    {
        if (ProjectContext.IsShared(projectId) && !allowSharedLayer)
        {
            throw new InvalidOperationException("Summary layer is read-only. Update the source project memories and rebuild the summary layer instead.");
        }
    }

    private static void EnsureMemoryWritable(MemoryItem entity, bool allowSharedLayer = false)
    {
        if (entity.IsReadOnly && !(allowSharedLayer && ProjectContext.IsShared(entity.ProjectId)))
        {
            throw new InvalidOperationException("This memory item belongs to the read-only summary layer.");
        }
    }

    private static MemoryDocument Map(MemoryItem entity)
        => new(
            entity.Id,
            entity.ExternalKey,
            entity.Scope,
            entity.MemoryType,
            entity.Title,
            entity.Content,
            entity.Summary,
            entity.SourceType,
            entity.SourceRef,
            entity.Tags,
            entity.Importance,
            entity.Confidence,
            entity.Version,
            entity.Status,
            entity.MetadataJson,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.ProjectId,
            entity.IsReadOnly);

    private static JobResult Map(MemoryJob job)
        => new(job.Id, job.JobType, job.Status, job.PayloadJson, job.Error, job.CreatedAt, job.StartedAt, job.CompletedAt, job.ProjectId);

    private static UserPreferenceResult MapUserPreference(MemoryItem entity)
    {
        var metadata = UserPreferenceMetadataSerializer.Deserialize(entity.MetadataJson);
        return new UserPreferenceResult(
            entity.Id,
            entity.SourceRef,
            metadata.Kind,
            entity.Title,
            entity.Content,
            metadata.Rationale,
            entity.Tags,
            entity.Importance,
            entity.Confidence,
            entity.Status,
            entity.CreatedAt,
            entity.UpdatedAt);
    }

    private static WorkingContextSection[] MapContext(IEnumerable<MemorySearchHit> hits)
        => hits.Select(x => new WorkingContextSection(x.MemoryId, x.Title, x.Excerpt, x.Excerpt, x.ProjectId)).ToArray();

    private sealed record UserPreferenceSearchResult(
        IReadOnlyList<UserPreferenceResult> Preferences,
        IReadOnlyList<WorkingContextCitation> Citations);

    private sealed record SearchDiagnostics(
        int KeywordHitCount,
        int VectorHitCount,
        int CandidateMemoryCount,
        int AuthorizedMemoryCount,
        int KeywordMemoryCount,
        int VectorMemoryCount)
    {
        public static SearchDiagnostics From(
            IReadOnlyList<ChunkSearchHit> keywordHits,
            IReadOnlyList<ChunkSearchHit> semanticHits,
            int candidateMemoryCount,
            int authorizedMemoryCount)
            => new(
                keywordHits.Count,
                semanticHits.Count,
                candidateMemoryCount,
                authorizedMemoryCount,
                keywordHits.Select(x => x.MemoryId).Distinct().Count(),
                semanticHits.Select(x => x.MemoryId).Distinct().Count());
    }

    private sealed record ReindexJobPayload(string ModelKey, Guid? MemoryItemId, string ProjectId);
    private sealed record SummaryRefreshJobPayload(string? ProjectId, IReadOnlyList<string> IncludedProjectIds, bool RebuildAll);
}

public sealed class LogQueryService(IApplicationDbContext dbContext, IRequestActorAccessor actorAccessor) : ILogQueryService
{
    public async Task<IReadOnlyList<LogEntryResult>> SearchAsync(LogQueryRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.LogsRead);
        var query = dbContext.RuntimeLogEntries.AsQueryable();
        var projectId = ProjectContext.Normalize(request.ProjectId);
        ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: false);
        var serviceNames = SplitFilterValues(request.ServiceName);
        var levels = SplitFilterValues(request.Level);

        query = query.Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, projectId));

        if (serviceNames.Length > 0)
        {
            query = query.Where(x => serviceNames.Contains(x.ServiceName));
        }

        if (levels.Length > 0)
        {
            query = query.Where(x => levels.Contains(x.Level));
        }

        if (!string.IsNullOrWhiteSpace(request.TraceId))
        {
            query = query.Where(x => x.TraceId == request.TraceId);
        }

        if (!string.IsNullOrWhiteSpace(request.RequestId))
        {
            query = query.Where(x => x.RequestId == request.RequestId);
        }

        if (request.From.HasValue)
        {
            var fromUtc = NormalizeUtc(request.From.Value);
            query = query.Where(x => x.CreatedAt >= fromUtc);
        }

        if (request.To.HasValue)
        {
            var toUtc = NormalizeUtc(request.To.Value);
            query = query.Where(x => x.CreatedAt <= toUtc);
        }

        if (!string.IsNullOrWhiteSpace(request.Query))
        {
            query = query.Where(x =>
                x.Message.Contains(request.Query) ||
                x.Exception.Contains(request.Query));
        }

        return await query
            .OrderByDescending(x => x.CreatedAt)
            .Take(request.Limit)
            .Select(x => new LogEntryResult(
                x.Id,
                x.ServiceName,
                x.Category,
                x.Level,
                x.Message,
                x.Exception,
                x.TraceId,
                x.RequestId,
                x.PayloadJson,
                x.CreatedAt,
                x.ProjectId))
            .ToListAsync(cancellationToken);
    }

    private static string[] SplitFilterValues(string? filter)
        => string.IsNullOrWhiteSpace(filter)
            ? []
            : filter
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    private static DateTimeOffset NormalizeUtc(DateTimeOffset value)
        => value.Offset == TimeSpan.Zero ? value : value.ToUniversalTime();

    public async Task<LogEntryResult?> GetAsync(long id, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.LogsRead);
        return await dbContext.RuntimeLogEntries
            .Where(x => x.Id == id)
            .Where(x => actor.IsAdmin ||
                        actor.AllowedProjectIds.Count == 0 ||
                        Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)))
            .Select(x => new LogEntryResult(
                x.Id,
                x.ServiceName,
                x.Category,
                x.Level,
                x.Message,
                x.Exception,
                x.TraceId,
                x.RequestId,
                x.PayloadJson,
                x.CreatedAt,
                x.ProjectId))
            .FirstOrDefaultAsync(cancellationToken);
    }
}

public sealed class BackgroundJobProcessor(
    IApplicationDbContext dbContext,
    IEmbeddingProvider embeddingProvider,
    IVectorStore vectorStore,
    IClock clock,
    IConversationAutomationService conversationAutomationService,
    ISourceSyncService sourceSyncService,
    IGovernanceService governanceService,
    IEvaluationService evaluationService,
    ISuggestedActionService suggestedActionService,
    IDashboardMemoryGraphIndexRefreshService memoryGraphIndexRefreshService,
    ICacheVersionStore cacheStore,
    IRequestActorAccessor actorAccessor,
    IMaintenanceCoordinator maintenanceCoordinator,
    ILogger<BackgroundJobProcessor> logger) : IBackgroundJobProcessor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ConversationJobStaleAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan GeneralJobStaleAfter = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ConversationJobTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GeneralJobTimeout = TimeSpan.FromMinutes(10);
    private static readonly string[] BackgroundJobOwnerScopes =
    [
        SecurityScopes.MemoryRead,
        SecurityScopes.MemoryWrite,
        SecurityScopes.PreferencesRead,
        SecurityScopes.PreferencesWrite
    ];

    public async Task<JobResult?> ProcessNextAsync(CancellationToken cancellationToken)
    {
        dbContext.ClearTrackedChanges();
        await RecoverStaleRunningJobsAsync(cancellationToken);
        if (!await maintenanceCoordinator.CanStartBackgroundJobAsync(cancellationToken))
        {
            return null;
        }

        var job = await dbContext.MemoryJobs
            .OrderBy(x => x.CreatedAt)
            .FirstOrDefaultAsync(x => x.Status == MemoryJobStatus.Pending, cancellationToken);

        if (job is null)
        {
            return null;
        }

        job.Status = MemoryJobStatus.Running;
        job.StartedAt = clock.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        await cacheStore.IncrementJobsAsync(cancellationToken);

        var previousActor = actorAccessor.Current;
        actorAccessor.Current = job.TenantId.HasValue && job.OwnerUserId.HasValue
            ? new ContextHubRequestActor(
                job.TenantId,
                job.OwnerUserId,
                "job-owner",
                TenantUserRole.Member,
                BackgroundJobOwnerScopes,
                [],
                true,
                IsServiceActor: true)
            : new ContextHubRequestActor(
                null,
                null,
                "background-job",
                null,
                BackgroundJobOwnerScopes,
                [],
                true,
                IsServiceActor: true);

        using var jobTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        jobTimeout.CancelAfter(GetJobTimeout(job.JobType));
        var jobCancellationToken = jobTimeout.Token;

        try
        {
            switch (job.JobType)
            {
                case MemoryJobType.Reindex:
                    await ProcessReindexAsync(job, jobCancellationToken);
                    break;
                case MemoryJobType.RefreshSummary:
                    await ProcessRefreshSummaryAsync(job, jobCancellationToken);
                    break;
                case MemoryJobType.IngestConversation:
                    await ProcessConversationCheckpointAsync(job, jobCancellationToken);
                    break;
                case MemoryJobType.PromoteConversationInsights:
                    await ProcessConversationPromotionAsync(job, jobCancellationToken);
                    break;
                case MemoryJobType.SyncSource:
                    await ProcessSourceSyncAsync(job, jobCancellationToken);
                    break;
                case MemoryJobType.AnalyzeGovernance:
                    await ProcessGovernanceAnalysisAsync(job, jobCancellationToken);
                    break;
                case MemoryJobType.RunEvaluation:
                    await ProcessEvaluationAsync(job, jobCancellationToken);
                    break;
                case MemoryJobType.ExecuteSuggestedAction:
                    await ProcessSuggestedActionAsync(job, jobCancellationToken);
                    break;
            }

            await InvalidateCachesAfterCompletedJobAsync(job, cancellationToken);
            await RefreshMemoryGraphIndexAfterMutationAsync(job.JobType, cancellationToken);

            job.Status = MemoryJobStatus.Completed;
            job.CompletedAt = clock.UtcNow;
            await dbContext.SaveChangesAsync(CancellationToken.None);
            await cacheStore.IncrementJobsAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            var error = ex is OperationCanceledException && !cancellationToken.IsCancellationRequested
                ? $"Job exceeded timeout of {GetJobTimeout(job.JobType)}."
                : ex.ToString();
            dbContext.ClearTrackedChanges();
            job = await dbContext.MemoryJobs.FirstAsync(x => x.Id == job.Id, CancellationToken.None);
            job.Status = MemoryJobStatus.Failed;
            job.Error = error;
            job.CompletedAt = clock.UtcNow;
            await dbContext.SaveChangesAsync(CancellationToken.None);
            await cacheStore.IncrementJobsAsync(CancellationToken.None);
        }
        finally
        {
            actorAccessor.Current = previousActor;
        }

        return new JobResult(job.Id, job.JobType, job.Status, job.PayloadJson, job.Error, job.CreatedAt, job.StartedAt, job.CompletedAt, job.ProjectId);
    }

    private static TimeSpan GetJobTimeout(MemoryJobType jobType)
        => jobType is MemoryJobType.IngestConversation or MemoryJobType.PromoteConversationInsights
            ? ConversationJobTimeout
            : GeneralJobTimeout;

    private async Task RecoverStaleRunningJobsAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var conversationCutoff = now - ConversationJobStaleAfter;
        var generalCutoff = now - GeneralJobStaleAfter;
        var staleJobs = await dbContext.MemoryJobs
            .Where(x => x.Status == MemoryJobStatus.Running &&
                        x.StartedAt.HasValue &&
                        ((x.JobType == MemoryJobType.IngestConversation ||
                          x.JobType == MemoryJobType.PromoteConversationInsights)
                            ? x.StartedAt.Value <= conversationCutoff
                            : x.StartedAt.Value <= generalCutoff))
            .OrderBy(x => x.CreatedAt)
            .Take(25)
            .ToListAsync(cancellationToken);

        if (staleJobs.Count == 0)
        {
            return;
        }

        foreach (var staleJob in staleJobs)
        {
            logger.LogWarning(
                "Recovering stale running job {JobId} of type {JobType} started at {StartedAt}.",
                staleJob.Id,
                staleJob.JobType,
                staleJob.StartedAt);
            staleJob.Status = MemoryJobStatus.Pending;
            staleJob.StartedAt = null;
            staleJob.Error = "Recovered stale running job for retry.";
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await cacheStore.IncrementJobsAsync(cancellationToken);
    }

    private async Task InvalidateCachesAfterCompletedJobAsync(MemoryJob job, CancellationToken cancellationToken)
    {
        switch (job.JobType)
        {
            case MemoryJobType.Reindex:
                await cacheStore.IncrementProjectAsync(job.ProjectId, cancellationToken);
                break;
            case MemoryJobType.RefreshSummary:
                await cacheStore.IncrementSharedAsync(cancellationToken);
                break;
            case MemoryJobType.SyncSource:
            case MemoryJobType.AnalyzeGovernance:
            case MemoryJobType.PromoteConversationInsights:
            case MemoryJobType.IngestConversation:
            case MemoryJobType.ExecuteSuggestedAction:
                await cacheStore.IncrementProjectAsync(job.ProjectId, cancellationToken);
                break;
        }
    }

    private async Task ProcessReindexAsync(MemoryJob job, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<ReindexJobPayload>(job.PayloadJson, JsonOptions)
            ?? new ReindexJobPayload(null, null, job.ProjectId);
        EmbeddingModelIdentity.RequireConfigured(payload.ModelKey, embeddingProvider.ModelKey);
        var chunks = dbContext.MemoryItemChunks.AsQueryable();

        if (job.TenantId.HasValue)
        {
            chunks = chunks.Where(x => x.MemoryItem!.TenantId == job.TenantId);
        }

        if (job.OwnerUserId.HasValue)
        {
            chunks = chunks.Where(x => x.MemoryItem!.OwnerUserId == job.OwnerUserId);
        }

        if (payload.MemoryItemId.HasValue)
        {
            chunks = chunks.Where(x => x.MemoryItemId == payload.MemoryItemId.Value);
            chunks = chunks.Where(x => Memory.Application.ProjectContext.Matches(x.MemoryItem!.ProjectId, job.ProjectId));
        }
        else
        {
            var projectId = ProjectContext.Normalize(payload.ProjectId, job.ProjectId);
            chunks = chunks.Where(x => Memory.Application.ProjectContext.Matches(x.MemoryItem!.ProjectId, projectId));
        }

        var list = await chunks
            .Where(x => !string.IsNullOrWhiteSpace(x.ChunkText))
            .ToListAsync(cancellationToken);
        var batchSize = Math.Max(1, embeddingProvider.BatchSize);
        for (var offset = 0; offset < list.Count; offset += batchSize)
        {
            var batch = list.Skip(offset).Take(batchSize).ToArray();
            var embeddings = await embeddingProvider.EmbedBatchAsync(
                batch.Select(chunk => new BatchEmbeddingItem(chunk.ChunkText, EmbeddingPurpose.Document, "reindex-chunk")).ToArray(),
                cancellationToken);

            if (embeddings.Count != batch.Length || embeddings.Any(embedding =>
                !string.Equals(embedding.ModelKey, embeddingProvider.ModelKey, StringComparison.Ordinal) ||
                embedding.Dimensions != embeddingProvider.Dimensions ||
                embedding.Values.Length != embedding.Dimensions || embedding.Values.Any(value => !float.IsFinite(value))))
            {
                throw new InvalidOperationException("Reindex embedding batch does not match the configured provider contract.");
            }

            for (var index = 0; index < batch.Length; index++)
            {
                var chunk = batch[index];
                var embedding = embeddings[index];
                await vectorStore.ReplaceChunkVectorAsync(
                    chunk.Id,
                    embedding,
                    cancellationToken);
            }
        }
    }

    private async Task ProcessRefreshSummaryAsync(MemoryJob job, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<SummaryRefreshJobPayload>(job.PayloadJson, JsonOptions)
            ?? new SummaryRefreshJobPayload(job.ProjectId, [], false);

        if (payload.RebuildAll || string.IsNullOrWhiteSpace(payload.ProjectId))
        {
            var projectIds = (await dbContext.MemoryItems
                .Select(x => x.ProjectId)
                .Distinct()
                .OrderBy(x => x)
                .ToListAsync(cancellationToken))
                .Where(x => !ProjectContext.IsShared(x) && !ProjectContext.IsUser(x))
                .Distinct(ProjectContext.IdentityComparer)
                .ToList();

            foreach (var projectId in projectIds)
            {
                await RefreshSharedSummaryForProjectAsync(projectId, [], cancellationToken);
            }

            return;
        }

        await RefreshSharedSummaryForProjectAsync(
            ProjectContext.Normalize(payload.ProjectId, job.ProjectId),
            payload.IncludedProjectIds,
            cancellationToken);
    }

    private async Task RefreshSharedSummaryForProjectAsync(
        string projectId,
        IReadOnlyList<string>? includedProjectIds,
        CancellationToken cancellationToken)
    {
        var normalizedProjectId = ProjectContext.Normalize(projectId);
        var projectIds = (includedProjectIds ?? [])
            .Select(x => ProjectContext.Normalize(x))
            .Append(normalizedProjectId)
            .Where(x => !ProjectContext.IsShared(x) && !ProjectContext.IsUser(x))
            .Distinct(ProjectContext.IdentityComparer)
            .ToArray();

        var matchingSummaries = await dbContext.MemoryItems
            .Where(x => ProjectContext.Matches(x.ProjectId, ProjectContext.SharedProjectId) &&
                        x.TenantId == null && x.OwnerUserId == null &&
                        x.MemoryType == MemoryType.Summary && x.SourceType == "summary-layer" &&
                        x.ExternalKey != null && x.ExternalKey.StartsWith(SharedSummaryExternalKeyPrefix) &&
                        ProjectContext.Matches(x.ExternalKey.Substring(SharedSummaryExternalKeyPrefix.Length), normalizedProjectId))
            .Take(2)
            .ToListAsync(cancellationToken);
        if (matchingSummaries.Count > 1)
        {
            throw new InvalidOperationException("Multiple shared summaries exist for the same project identity.");
        }
        var entity = matchingSummaries.SingleOrDefault();
        if (entity is not null && !ProjectContext.Matches(entity.SourceRef, normalizedProjectId))
        {
            throw new InvalidOperationException("Shared summary source reference does not match its project identity.");
        }
        var summaryProjectId = entity?.SourceRef ?? normalizedProjectId;

        var sourceItems = await dbContext.MemoryItems
            .Where(x => Memory.Application.ProjectContext.IdentityKeys(projectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)))
            .Where(x => x.Status == MemoryStatus.Active)
            .Where(x =>
                x.MemoryType == MemoryType.Fact ||
                x.MemoryType == MemoryType.Decision ||
                x.MemoryType == MemoryType.Artifact)
            .OrderByDescending(x => x.Importance)
            .ThenByDescending(x => x.Confidence)
            .ThenByDescending(x => x.UpdatedAt)
            .Take(40)
            .ToListAsync(cancellationToken);

        var citations = sourceItems
            .Select(x => new SummaryCitation(x.Id, x.ProjectId, x.Title, x.SourceRef))
            .ToArray();
        var content = sourceItems.Count == 0
            ? "No reusable project knowledge is available yet."
            : string.Join(Environment.NewLine, sourceItems.Select(x => $"- [{x.ProjectId}] {x.Title}: {x.Summary}"));
        var summary = sourceItems.Count == 0
            ? $"No shared summary is available for project '{summaryProjectId}'."
            : $"Shared summary for project '{summaryProjectId}' and {Math.Max(0, projectIds.Length - 1)} referenced project(s).";

        if (entity is null)
        {
            var createdAt = clock.UtcNow;
            entity = new MemoryItem
            {
                ProjectId = ProjectContext.SharedProjectId,
                ExternalKey = BuildSharedSummaryExternalKey(normalizedProjectId),
                Scope = MemoryScope.Project,
                MemoryType = MemoryType.Summary,
                Title = $"Shared summary for {normalizedProjectId}",
                SourceType = "summary-layer",
                SourceRef = normalizedProjectId,
                IsReadOnly = true,
                CreatedAt = createdAt,
                ValidFrom = createdAt
            };
            await dbContext.MemoryItems.AddAsync(entity, cancellationToken);
        }

        entity.Title = $"Shared summary for {summaryProjectId}";
        entity.Content = content;
        entity.Summary = summary;
        entity.Tags = ["summary-layer", $"project:{summaryProjectId}"];
        entity.Importance = 0.85m;
        entity.Confidence = 0.8m;
        entity.Version = entity.Version <= 0 ? 1 : entity.Version + 1;
        entity.Status = MemoryStatus.Active;
        entity.MetadataJson = JsonSerializer.Serialize(new SharedSummaryMetadata(projectIds, citations), JsonOptions);
        entity.UpdatedAt = clock.UtcNow;
        entity.IsReadOnly = true;

        await dbContext.MemoryItemRevisions.AddAsync(new MemoryItemRevision
        {
            MemoryItemId = entity.Id,
            Version = entity.Version,
            Title = entity.Title,
            Content = entity.Content,
            Summary = entity.Summary,
            MetadataJson = entity.MetadataJson,
            ChangedBy = "summary-refresh",
            CreatedAt = clock.UtcNow
        }, cancellationToken);

        var existingChunks = await dbContext.MemoryItemChunks
            .Where(x => x.MemoryItemId == entity.Id)
            .ToListAsync(cancellationToken);
        if (existingChunks.Count > 0)
        {
            dbContext.MemoryItemChunks.RemoveRange(existingChunks);
        }

        foreach (var draft in ChunkingServiceChunk(entity.Content))
        {
            await dbContext.MemoryItemChunks.AddAsync(new MemoryItemChunk
            {
                MemoryItemId = entity.Id,
                ChunkKind = ChunkKind.Document,
                ChunkIndex = draft.Index,
                ChunkText = draft.Text,
                MetadataJson = draft.MetadataJson,
                CreatedAt = clock.UtcNow
            }, cancellationToken);
        }
    }

    private async Task ProcessConversationCheckpointAsync(MemoryJob job, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<ConversationCheckpointJobPayload>(job.PayloadJson, JsonOptions)
            ?? throw new InvalidOperationException("Conversation checkpoint payload is invalid.");
        await conversationAutomationService.ProcessCheckpointJobAsync(payload.CheckpointId, cancellationToken);
    }

    private async Task ProcessConversationPromotionAsync(MemoryJob job, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<ConversationPromotionJobPayload>(job.PayloadJson, JsonOptions)
            ?? throw new InvalidOperationException("Conversation promotion payload is invalid.");
        await conversationAutomationService.PromotePendingInsightsAsync(payload.ConversationId, payload.ProjectId, cancellationToken);
    }

    private Task ProcessSourceSyncAsync(MemoryJob job, CancellationToken cancellationToken)
        => sourceSyncService.ProcessSyncJobAsync(job.Id, cancellationToken);

    private async Task RefreshMemoryGraphIndexAfterMutationAsync(
        MemoryJobType jobType,
        CancellationToken cancellationToken)
    {
        if (jobType is not (MemoryJobType.Reindex or MemoryJobType.RefreshSummary or MemoryJobType.SyncSource))
        {
            return;
        }

        try
        {
            await memoryGraphIndexRefreshService.RefreshAsync("event", null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Memory graph index event refresh failed after {JobType}.", jobType);
        }
    }

    private async Task ProcessGovernanceAnalysisAsync(MemoryJob job, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<GovernanceAnalysisJobPayload>(job.PayloadJson, JsonOptions)
            ?? throw new InvalidOperationException("Governance analysis payload is invalid.");
        await governanceService.AnalyzeAsync(payload.ProjectId, cancellationToken);
    }

    private async Task ProcessEvaluationAsync(MemoryJob job, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<EvaluationRunRequest>(job.PayloadJson, JsonOptions)
            ?? throw new InvalidOperationException("Evaluation run payload is invalid.");
        await evaluationService.RunAsync(payload, cancellationToken);
    }

    private async Task ProcessSuggestedActionAsync(MemoryJob job, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<ExecuteSuggestedActionPayload>(job.PayloadJson, JsonOptions)
            ?? throw new InvalidOperationException("Suggested action payload is invalid.");
        await suggestedActionService.AcceptAsync(payload.ActionId, cancellationToken);
    }

    private static IReadOnlyList<ChunkDraft> ChunkingServiceChunk(string content)
        => new ChunkingService().Chunk(MemoryType.Summary, "summary-layer", content);

    private const string SharedSummaryExternalKeyPrefix = "shared-summary:";

    private static string BuildSharedSummaryExternalKey(string projectId)
        => SharedSummaryExternalKeyPrefix + ProjectContext.Normalize(projectId);

    private sealed record ReindexJobPayload(string? ModelKey, Guid? MemoryItemId, string ProjectId);
    private sealed record SummaryRefreshJobPayload(string? ProjectId, IReadOnlyList<string> IncludedProjectIds, bool RebuildAll);
    private sealed record ConversationCheckpointJobPayload(Guid CheckpointId);
    private sealed record ConversationPromotionJobPayload(string ConversationId, string ProjectId);
    private sealed record GovernanceAnalysisJobPayload(string ProjectId);
    private sealed record ExecuteSuggestedActionPayload(Guid ActionId);
    private sealed record SummaryCitation(Guid MemoryId, string ProjectId, string Title, string SourceRef);
    private sealed record SharedSummaryMetadata(IReadOnlyList<string> SourceProjects, IReadOnlyList<SummaryCitation> Citations);
}

public static class DependencyInjection
{
    public static IServiceCollection AddMemoryApplication(this IServiceCollection services)
    {
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IEffectiveRightsEvaluator, EffectiveRightsEvaluator>();
        services.AddSingleton<ICanonicalTagResolver, CanonicalTagResolver>();
        services.AddScoped<IPlatformFoundationStore, PlatformFoundationStore>();
        services.AddScoped<IManagedTransferService, ManagedTransferService>();
        services.AddScoped<IManagedFileKeyRotationService, ManagedFileKeyRotationService>();
        services.AddScoped<IManagedFileDownloadService, ManagedFileDownloadService>();
        services.AddScoped<IManagedFileUploadAdmissionService, ManagedFileUploadAdmissionService>();
        services.AddScoped<IManagedObjectReconciliationService, ManagedObjectReconciliationService>();
        services.AddSingleton<ManagedObjectReclaimWorker>();
        services.AddSingleton<IManagedObjectReclaimReconciler, ManagedObjectReclaimReconciler>();
        services.AddScoped<IManagedFileService, ManagedFileService>();
        services.AddScoped<IManagedFileReadService, ManagedFileReadService>();
        services.AddScoped<IManagedFileCanonicalTagAssignmentService, ManagedFileCanonicalTagAssignmentService>();
        services.AddScoped<IMemoryCanonicalTagAssignmentService, MemoryCanonicalTagAssignmentService>();
        services.AddScoped<IManagedFileDisclosureService, ManagedFileDisclosureService>();
        services.AddScoped<IManagedFileInlineReadService, ManagedFileInlineReadService>();
        services.AddScoped<IManagedFileDeletionReconciler, ManagedFileDeletionReconciler>();
        services.AddScoped<IManagedFileProjectionReconciler, ManagedFileProjectionReconciler>();
        services.AddScoped<ManagedFileScanPolicyReconciler>();
        services.AddScoped<ICanonicalTagGovernanceService, CanonicalTagGovernanceService>();
        services.AddScoped<ICanonicalTagBackgroundReconciler, CanonicalTagBackgroundReconciler>();
        services.AddSingleton<IHighAssuranceApprovalVerifier, DenyHighAssuranceApprovalVerifier>();
        services.AddScoped<IMfaAuthorityCoordinator, MfaAuthorityCoordinator>();
        services.AddScoped<IStepUpAuthenticationService, StepUpAuthenticationService>();
        services.AddScoped<IStepUpAssertionIssuer>(provider => (StepUpAuthenticationService)provider.GetRequiredService<IStepUpAuthenticationService>());
        services.AddScoped<IWebAuthnCeremonyVerifier, Fido2WebAuthnCeremonyVerifier>();
        services.AddScoped<IMultiFactorAuthenticationService, MultiFactorAuthenticationService>();
        services.AddScoped<ISecretManagementService, SecretManagementService>();
        services.AddScoped<ISecretManagementReadService, SecretManagementReadService>();
        services.AddScoped<ISshCertificateService, SshCertificateService>();
        services.AddScoped<ISecretReconciliationService, SecretReconciliationService>();
        services.AddSingleton<ISshCertificateIssuer, DisabledSshCertificateIssuer>();
        services.AddScoped<IRequestActorAccessor, RequestActorAccessor>();
        services.AddScoped<IChunkingService, ChunkingService>();
        services.AddScoped<IContextHubBootstrapService, ContextHubBootstrapService>();
        services.AddScoped<IAccessibleProjectService, AccessibleProjectService>();
        services.AddScoped<IGovernanceProjectScopeResolver, GovernanceProjectScopeResolver>();
        services.AddScoped<IDailyMemoryReviewService, DailyMemoryReviewService>();
        services.AddScoped<IKnowledgeReviewService, KnowledgeReviewService>();
        services.AddScoped<IScheduledGovernanceReliabilityService, ScheduledGovernanceReliabilityService>();
        services.AddScoped<IScheduledGovernanceService, ScheduledGovernanceService>();
        services.AddScoped<IFullGovernancePlanService, FullGovernancePlanService>();
        services.AddScoped<IGovernanceBatchExecutor, GovernanceBatchExecutor>();
        services.AddScoped<IDurableMemoryGovernanceService, DurableMemoryGovernanceService>();
        services.AddScoped<IMemoryManifestService, MemoryManifestService>();
        services.AddScoped<IProjectInformationService, ProjectInformationService>();
        services.AddScoped<IProjectDiscussionService, ProjectDiscussionService>();
        services.AddScoped<IProjectWorkItemService>(provider => new ProjectWorkItemService(
            provider.GetRequiredService<IApplicationDbContext>(), provider.GetRequiredService<IRequestActorAccessor>(),
            provider.GetRequiredService<IClock>(), () => provider.GetRequiredService<IWorkItemEditingService>()));
        services.AddScoped<IWorkItemEditingService, WorkItemEditingService>();
        services.AddScoped<IAgentExecutionService, AgentExecutionService>();
        services.AddScoped<IAgentExecutionResourceResolver, AgentExecutionResourceResolver>();
        services.AddScoped<IPlatformProjectionService, PlatformProjectionService>();
        services.AddSingleton<ISkillSandboxSelfTestRunner, DisabledSkillSandboxSelfTestRunner>();
        services.AddScoped<ISkillService, SkillService>();
        services.AddScoped<ISkillCanonicalTagAssignmentService, SkillCanonicalTagAssignmentService>();
        services.AddScoped<ISkillCanonicalTagBindingService, SkillCanonicalTagBindingService>();
        services.AddScoped<ISuggestedActionReconciliationService, SuggestedActionReconciliationService>();
        services.AddScoped<IMemoryService, MemoryService>();
        services.AddScoped<IMemoryEditingService, MemoryEditingService>();
        services.AddScoped<IProjectArtifactExchangeService, ProjectArtifactExchangeService>();
        services.AddScoped<IDashboardQueryService, DashboardQueryService>();
        services.AddScoped<ManagedFileUsageService>();
        services.AddScoped<ManagedFileAssessmentMonitorService>();
        services.AddScoped<IDashboardMemoryGraphIndexBuilder, DashboardMemoryGraphIndexBuilder>();
        services.AddScoped<IDashboardMemoryGraphIndexRefreshService, DashboardMemoryGraphIndexRefreshService>();
        services.AddScoped<IMemoryTransferService, MemoryTransferService>();
        services.AddScoped<ILogQueryService, LogQueryService>();
        services.AddScoped<IPerformanceProbeService, PerformanceProbeService>();
        services.AddScoped<IInstanceBehaviorSettingsAccessor, InstanceBehaviorSettingsAccessor>();
        services.AddScoped<IConversationAutomationService, ConversationAutomationService>();
        services.AddScoped<IConversationAdjudicationService, ConversationAdjudicationService>();
        services.AddScoped<IWorkItemProposalWorkflow, WorkItemProposalWorkflow>();
        services.AddScoped<IChatGptProposalService>(provider => new ChatGptProposalService(
            provider.GetRequiredService<IApplicationDbContext>(), provider.GetRequiredService<IMemoryService>(),
            provider.GetRequiredService<IProjectInformationService>(), provider.GetRequiredService<IProjectArtifactExchangeService>(),
            provider.GetRequiredService<IManagedFileService>(), provider.GetRequiredService<IProjectDiscussionService>(),
            provider.GetRequiredService<ISuggestedActionService>(), provider.GetRequiredService<IRequestActorAccessor>(),
            provider.GetRequiredService<IClock>(), provider.GetRequiredService<ILogger<ChatGptProposalService>>(),
            () => provider.GetRequiredService<IWorkItemProposalWorkflow>(),
            () => provider.GetRequiredService<IMemoryEditProposalWorkflow>()));
        services.AddScoped<ITenantSecurityService, TenantSecurityService>();
        services.AddScoped<ISourceConnectionService, SourceConnectionService>();
        services.AddScoped<ISourceSyncService, SourceSyncService>();
        services.AddScoped<IGovernanceService, GovernanceService>();
        services.AddScoped<IEvaluationService, EvaluationService>();
        services.AddScoped<ISuggestedActionService, SuggestedActionService>();
        services.AddScoped<IBackgroundJobQueue, BackgroundJobQueue>();
        services.AddScoped<IBackgroundJobProcessor, BackgroundJobProcessor>();
        return services;
    }
}
