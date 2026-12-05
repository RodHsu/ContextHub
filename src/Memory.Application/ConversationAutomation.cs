using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Memory.Domain;

namespace Memory.Application;

public sealed class InstanceBehaviorSettingsAccessor(
    IApplicationDbContext dbContext,
    IOptions<ContextHubOptions> options) : IInstanceBehaviorSettingsAccessor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _instanceId = string.IsNullOrWhiteSpace(options.Value.InstanceId)
        ? ProjectContext.DefaultProjectId
        : options.Value.InstanceId.Trim();

    public async Task<InstanceBehaviorSettingsResult> GetCurrentAsync(CancellationToken cancellationToken)
    {
        var row = await dbContext.InstanceSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.InstanceId == _instanceId &&
                     x.SettingKey == "behavior",
                cancellationToken);

        if (row is null)
        {
            return CreateDefault();
        }

        return InstanceBehaviorSettingsSerializer.DeserializeOrDefault(row.ValueJson, CreateDefault);
    }

    internal static InstanceBehaviorSettingsResult CreateDefault()
        => new(
            ConversationAutomationEnabled: true,
            HostEventIngestionEnabled: true,
            AgentSupplementalIngestionEnabled: true,
            IdleThresholdMinutes: 20,
            PromotionMode: "Automatic",
            ExcerptMaxLength: 240,
            DefaultProjectId: ProjectContext.DefaultProjectId,
            DefaultQueryMode: MemoryQueryMode.CurrentOnly,
            DefaultUseSummaryLayer: false,
            SharedSummaryAutoRefreshEnabled: true,
            SnapshotPolling: DashboardSnapshotPollingDefaults.Create(),
            OverviewPollingSeconds: 5,
            MetricsPollingSeconds: 5,
            JobsPollingSeconds: 5,
            LogsPollingSeconds: 5,
            PerformancePollingSeconds: 5);
}

public sealed class ConversationAutomationService(
    IApplicationDbContext dbContext,
    IMemoryService memoryService,
    IBackgroundJobQueue jobQueue,
    IClock clock,
    IInstanceBehaviorSettingsAccessor behaviorSettingsAccessor,
    IRequestActorAccessor actorAccessor,
    IMaintenanceCoordinator maintenanceCoordinator) : IConversationAutomationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ConversationIngestResult> IngestAsync(ConversationIngestRequest request, CancellationToken cancellationToken)
    {
        Validate(request);

        var behavior = await behaviorSettingsAccessor.GetCurrentAsync(cancellationToken);
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        if (!actor.IsServiceActor)
        {
            await maintenanceCoordinator.EnsureWriteAllowedAsync("conversation_ingest", cancellationToken);
        }

        var effectiveProjectId = ProjectContext.Normalize(request.ProjectId, behavior.DefaultProjectId);
        ActorAuthorization.EnsureProjectAllowed(actor, effectiveProjectId, write: true);
        EnsureToolCallProjectGrants(request.ToolCalls, effectiveProjectId, actor);
        var (tenantId, ownerUserId) = RequireActorIdentity(actor);
        var projectName = request.ProjectName?.Trim() ?? string.Empty;
        var session = await ApplySessionActorScope(dbContext.ConversationSessions, actor)
            .FirstOrDefaultAsync(
                x => x.ConversationId == request.ConversationId.Trim() &&
                     x.SourceSystem == request.SourceSystem.Trim(),
                cancellationToken);

        if (session is null)
        {
            session = new ConversationSession
            {
                TenantId = tenantId,
                OwnerUserId = ownerUserId,
                ConversationId = request.ConversationId.Trim(),
                ProjectId = effectiveProjectId,
                ProjectName = projectName,
                TaskId = request.TaskId?.Trim() ?? string.Empty,
                SourceSystem = request.SourceSystem.Trim(),
                Status = "Active",
                LastTurnId = request.TurnId.Trim(),
                StartedAt = clock.UtcNow,
                LastCheckpointAt = clock.UtcNow,
                UpdatedAt = clock.UtcNow
            };
            await dbContext.ConversationSessions.AddAsync(session, cancellationToken);
        }
        else
        {
            session.ProjectId = effectiveProjectId;
            session.TenantId = tenantId;
            session.OwnerUserId = ownerUserId;
            session.ProjectName = projectName;
            session.TaskId = request.TaskId?.Trim() ?? session.TaskId;
            session.LastTurnId = request.TurnId.Trim();
            session.LastCheckpointAt = clock.UtcNow;
            session.UpdatedAt = clock.UtcNow;
        }

        var checkpointDedupKey = Hash(
            "conversation-checkpoint-v2",
            tenantId.ToString("D"),
            ownerUserId.ToString("D"),
            request.SourceSystem.Trim(),
            request.ConversationId.Trim(),
            request.TurnId.Trim(),
            request.EventType.ToString(),
            request.SourceKind.ToString());

        var existingCheckpoint = await ApplyCheckpointActorScope(dbContext.ConversationCheckpoints, actor)
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.DedupKey == checkpointDedupKey && x.SessionId == session.Id,
                cancellationToken);

        if (existingCheckpoint is not null)
        {
            var existingJobId = await FindExistingCheckpointJobIdAsync(existingCheckpoint.Id, cancellationToken);

            return new ConversationIngestResult(
                session.Id,
                existingCheckpoint.Id,
                existingJobId,
                existingCheckpoint.ProjectId,
                existingCheckpoint.ProjectName,
                existingJobId.HasValue);
        }

        var metadata = new ConversationCheckpointMetadata(
            BuildCandidateProjectIds(request, effectiveProjectId),
            BuildProjectHints(request));

        var checkpoint = new ConversationCheckpoint
        {
            SessionId = session.Id,
            TenantId = tenantId,
            OwnerUserId = ownerUserId,
            ConversationId = session.ConversationId,
            TurnId = request.TurnId.Trim(),
            ProjectId = effectiveProjectId,
            ProjectName = projectName,
            TaskId = request.TaskId?.Trim() ?? string.Empty,
            SourceSystem = session.SourceSystem,
            EventType = request.EventType,
            SourceKind = request.SourceKind,
            SourceRef = request.SourceRef.Trim(),
            UserMessageSummary = NormalizeText(request.UserMessageSummary),
            AgentMessageSummary = NormalizeText(request.AgentMessageSummary),
            ToolCallsJson = JsonSerializer.Serialize(request.ToolCalls ?? [], JsonOptions),
            SessionSummary = NormalizeText(request.SessionSummary),
            ShortExcerpt = BuildShortExcerpt(request, behavior.ExcerptMaxLength),
            DedupKey = checkpointDedupKey,
            MetadataJson = JsonSerializer.Serialize(metadata, JsonOptions),
            CreatedAt = clock.UtcNow
        };

        await dbContext.ConversationCheckpoints.AddAsync(checkpoint, cancellationToken);

        Guid? jobId = null;
        if (ShouldScheduleAutomation(request.SourceKind, behavior))
        {
            var job = new MemoryJob
            {
                TenantId = tenantId,
                OwnerUserId = ownerUserId,
                ProjectId = effectiveProjectId,
                JobType = MemoryJobType.IngestConversation,
                Status = MemoryJobStatus.Pending,
                PayloadJson = JsonSerializer.Serialize(new ConversationCheckpointJobPayload(checkpoint.Id), JsonOptions),
                CreatedAt = clock.UtcNow
            };

            await dbContext.MemoryJobs.AddAsync(job, cancellationToken);
            jobId = job.Id;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        if (jobId.HasValue)
        {
            await jobQueue.PublishSignalAsync(jobId.Value, cancellationToken);
        }

        return new ConversationIngestResult(
            session.Id,
            checkpoint.Id,
            jobId,
            effectiveProjectId,
            projectName,
            jobId.HasValue);
    }

    public async Task<IReadOnlyList<ConversationSessionResult>> ListSessionsAsync(ConversationSessionListRequest request, CancellationToken cancellationToken)
    {
        var query = dbContext.ConversationSessions.AsNoTracking().AsQueryable();
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        query = ApplySessionActorScope(query, actor);
        if (actor.AllowedProjectIds.Count > 0)
        {
            query = query.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
        }

        if (!string.IsNullOrWhiteSpace(request.ProjectId))
        {
            var projectId = ProjectContext.Normalize(request.ProjectId);
            ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: false);
            query = query.Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, projectId));
        }

        if (!string.IsNullOrWhiteSpace(request.SourceSystem))
        {
            query = query.Where(x => x.SourceSystem == request.SourceSystem.Trim());
        }

        if (!string.IsNullOrWhiteSpace(request.ConversationId))
        {
            query = query.Where(x => x.ConversationId == request.ConversationId.Trim());
        }

        return await query
            .OrderByDescending(x => x.UpdatedAt)
            .Take(Math.Clamp(request.Limit, 1, 200))
            .Select(x => new ConversationSessionResult(
                x.Id,
                x.ConversationId,
                x.ProjectId,
                x.ProjectName,
                x.TaskId,
                x.SourceSystem,
                x.Status,
                x.LastTurnId,
                x.StartedAt,
                x.LastCheckpointAt,
                x.UpdatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ConversationInsightResult>> ListInsightsAsync(ConversationInsightListRequest request, CancellationToken cancellationToken)
    {
        var query = dbContext.ConversationInsights.AsNoTracking().AsQueryable();
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        query = ApplyInsightActorScope(query, actor);
        if (actor.AllowedProjectIds.Count > 0)
        {
            query = query.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
        }

        if (!string.IsNullOrWhiteSpace(request.ProjectId))
        {
            var projectId = ProjectContext.Normalize(request.ProjectId);
            ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: false);
            query = query.Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, projectId));
        }

        if (!string.IsNullOrWhiteSpace(request.ConversationId))
        {
            query = query.Where(x => x.ConversationId == request.ConversationId.Trim());
        }

        if (request.PromotionStatus.HasValue)
        {
            query = query.Where(x => x.PromotionStatus == request.PromotionStatus.Value);
        }

        if (request.InsightType.HasValue)
        {
            query = query.Where(x => x.InsightType == request.InsightType.Value);
        }

        if (request.ReviewFilter != KnowledgeReviewInsightFilter.None)
        {
            var includeHighSignal = request.ReviewFilter == KnowledgeReviewInsightFilter.HighSignalAndExceptions;
            query = query.Where(x => x.PromotionStatus == ConversationPromotionStatus.Deferred ||
                                     x.PromotionStatus == ConversationPromotionStatus.RequiresUserDecision ||
                                     x.PromotionStatus == ConversationPromotionStatus.HostBlocked ||
                                     (includeHighSignal && x.PromotionStatus == ConversationPromotionStatus.Pending &&
                                      x.Importance >= KnowledgeReviewService.MinimumInsightImportance &&
                                      x.Confidence >= KnowledgeReviewService.MinimumInsightConfidence));
        }

        return await query
            .OrderByDescending(x => x.UpdatedAt)
            .Skip(Math.Max(0, request.Offset))
            .Take(Math.Clamp(request.Limit, 1, 400))
            .Select(x => new ConversationInsightResult(
                x.Id,
                x.SessionId,
                x.CheckpointId,
                x.ConversationId,
                x.TurnId,
                x.ProjectId,
                x.ProjectName,
                x.TaskId,
                x.SourceSystem,
                x.SourceKind,
                x.InsightType,
                x.Title,
                x.Content,
                x.Summary,
                x.SourceRef,
                x.Tags,
                x.Importance,
                x.Confidence,
                x.DedupKey,
                x.PromotionStatus,
                x.PromotedMemoryId,
                x.Error,
                x.CreatedAt,
                x.UpdatedAt)
            {
                GovernanceReason = x.GovernanceReason,
                GovernanceRunId = x.GovernanceRunId,
                GovernanceRetryCount = x.GovernanceRetryCount,
                GovernanceUpdatedAt = x.GovernanceUpdatedAt
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<ConversationInsightResult?> GetInsightAsync(Guid insightId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        var query = ApplyInsightActorScope(dbContext.ConversationInsights.AsNoTracking(), actor);
        if (actor.AllowedProjectIds.Count > 0)
        {
            query = query.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
        }

        var insight = await query.FirstOrDefaultAsync(x => x.Id == insightId, cancellationToken);
        if (insight is null)
        {
            return null;
        }

        ActorAuthorization.EnsureProjectAllowed(actor, insight.ProjectId, write: false);
        return MapInsight(insight);
    }

    public async Task<ConversationInsightResult?> GetInsightForScheduledClaimAsync(Guid insightId, string projectId,
        DateTimeOffset updatedAt, ConversationPromotionStatus promotionStatus, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.ScheduledGovernance);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: true);
        if (!actor.IsAdmin || actor.TenantId is not { } tenantId || actor.UserId is not { } userId)
            return null;

        var candidates = GovernanceProjectScopeResolver.WithDurableWriteGrant(
            dbContext, dbContext.ConversationInsights.AsNoTracking(), tenantId);
        var insight = await candidates.SingleOrDefaultAsync(row => row.Id == insightId &&
            row.TenantId == tenantId && row.OwnerUserId == userId && ProjectContext.Matches(row.ProjectId, projectId) &&
            row.UpdatedAt == updatedAt && row.PromotionStatus == promotionStatus, cancellationToken);
        return insight is null ? null : MapInsight(insight);
    }

    public async Task<ConversationInsightResult> RetryInsightAsync(ConversationInsightGovernanceRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ValidateGovernanceRunId(request.GovernanceRunId);
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new InvalidOperationException("A governance retry reason is required.");
        }
        if (string.IsNullOrWhiteSpace(request.GovernanceRunId))
        {
            throw new InvalidOperationException("GovernanceRunId is required for an explicit insight retry.");
        }
        var insight = await LoadGovernableInsightAsync(request.InsightId, actor, cancellationToken);
        ActorAuthorization.EnsureProjectAllowed(actor, insight.ProjectId, write: true);
        var normalizedReason = request.Reason.Trim();
        var normalizedRunId = request.GovernanceRunId.Trim();
        if (insight.PromotionStatus == ConversationPromotionStatus.Pending &&
            string.Equals(insight.GovernanceReason, normalizedReason, StringComparison.Ordinal) &&
            string.Equals(insight.GovernanceRunId, normalizedRunId, StringComparison.Ordinal))
        {
            // Pending is not converged unless a durable promotion job still
            // exists. The insight update and queue insert cannot share one
            // transaction, so an exact replay must repair a missing job rather
            // than permanently preserving an unprocessable zombie candidate.
            await EnqueuePromotionJobIfNeededAsync(
                insight.ConversationId,
                insight.ProjectId,
                cancellationToken);
            return MapInsight(insight);
        }
        if (insight.PromotionStatus is ConversationPromotionStatus.Promoted or ConversationPromotionStatus.Skipped)
        {
            return MapInsight(insight);
        }

        var now = clock.UtcNow;
        var (tenantId, ownerUserId) = RequireInsightIdentity(insight);
        var currentFingerprint = await GovernanceEvidenceFingerprint.BuildAsync(
            dbContext, insight.ProjectId, tenantId, ownerUserId,
            insight.PromotedMemoryId, null, insight.Id,
            GovernanceEvidenceFingerprint.InsightPayload(insight), cancellationToken,
            [insight.Id.ToString("D"), insight.Title],
            insight.Title,
            insight.Summary);
        insight.PromotionStatus = ConversationPromotionStatus.Pending;
        insight.Error = string.Empty;
        insight.GovernanceReason = normalizedReason;
        insight.GovernanceRunId = normalizedRunId;
        insight.GovernanceRetryCount++;
        insight.GovernanceUpdatedAt = now;
        insight.GovernanceLastReevaluatedAt = now;
        insight.GovernanceEvidenceChangedSinceBlock =
            !string.Equals(insight.GovernanceEvidenceFingerprint, currentFingerprint, StringComparison.Ordinal) ||
            !string.Equals(insight.GovernancePolicyVersion, GovernanceEvidenceFingerprint.PolicyVersion, StringComparison.Ordinal);
        if (insight.GovernanceEvidenceChangedSinceBlock)
        {
            insight.GovernanceLastEvidenceChangedAt = now;
        }
        insight.GovernancePolicyVersion = GovernanceEvidenceFingerprint.PolicyVersion;
        insight.GovernanceEvidenceFingerprint = currentFingerprint;
        insight.GovernanceBlockedAt = null;
        insight.GovernanceBlockingLayer = string.Empty;
        insight.GovernanceReasonClass = string.Empty;
        insight.GovernanceRelatedTool = string.Empty;
        insight.UpdatedAt = now;
        await AddInsightGovernanceAuditAsync(insight, "Retry", cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await EnqueuePromotionJobIfNeededAsync(insight.ConversationId, insight.ProjectId, cancellationToken);
        return MapInsight(insight);
    }

    public async Task<ConversationInsightResult> SkipInsightAsync(ConversationInsightGovernanceRequest request, CancellationToken cancellationToken)
        => (await SkipInsightCoreAsync(request, null, cancellationToken)).Insight;

    public async Task<ConversationInsightSkipOutcome> SkipInsightWithEvidenceAsync(ConversationInsightGovernanceRequest request,
        ConversationInsightSemanticEvidence evidence, CancellationToken cancellationToken)
        => (await SkipInsightCoreAsync(request, evidence, cancellationToken)).Outcome;

    public async Task<ConversationInsightSkipOutcome> SkipClaimedInsightWithEvidenceAsync(ConversationInsightGovernanceRequest request,
        ConversationInsightSemanticEvidence evidence, IScheduledGovernanceInsightCommit commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(commit);
        return (await SkipInsightCoreAsync(request, evidence, cancellationToken, commit)).Outcome;
    }

    private async Task<(ConversationInsightResult Insight, ConversationInsightSkipOutcome Outcome)> SkipInsightCoreAsync(
        ConversationInsightGovernanceRequest request, ConversationInsightSemanticEvidence? evidence,
        CancellationToken cancellationToken, IScheduledGovernanceInsightCommit? claimCommit = null)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        if (claimCommit is not null)
            ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.ScheduledGovernance);
        ValidateGovernanceRunId(request.GovernanceRunId);
        await using var transaction = await dbContext.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var insight = await LoadGovernableInsightAsync(request.InsightId, actor, cancellationToken, track: evidence is null);
        ActorAuthorization.EnsureProjectAllowed(actor, insight.ProjectId, write: true);
        var runId = request.GovernanceRunId?.Trim() ?? string.Empty;
        if (claimCommit is not null && await claimCommit.TryReplayAsync(actor, runId, insight.Id, insight.ProjectId,
                evidence!.InsightUpdatedAt, evidence.MemoryId, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return (MapInsight(insight), ConversationInsightSkipOutcome.Replayed);
        }
        if (insight.PromotionStatus is ConversationPromotionStatus.Promoted or ConversationPromotionStatus.Skipped)
        {
            await transaction.CommitAsync(cancellationToken);
            return (MapInsight(insight), ConversationInsightSkipOutcome.AlreadyTerminal);
        }
        var initialStatus = insight.PromotionStatus;
        var initialUpdatedAt = insight.UpdatedAt;
        var deferredSkip = evidence?.DeferredEvidenceHash is not null;
        if (evidence is not null && !await HasCurrentSkipEvidenceAsync(actor, insight, evidence, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return (MapInsight(insight), ConversationInsightSkipOutcome.EvidenceChanged);
        }

        if (!deferredSkip && insight.PromotionStatus is not (ConversationPromotionStatus.Pending or ConversationPromotionStatus.Failed))
        {
            throw new InvalidOperationException(
                $"Conversation insight '{insight.Id}' cannot be skipped from governance state '{insight.PromotionStatus}'. Use the explicit retry or disposition workflow.");
        }

        if (claimCommit is null)
        {
            await WriteSkipAsync(cancellationToken);
        }
        else if (!await claimCommit.TryCommitAsync(actor, runId, insight.Id, insight.ProjectId, initialUpdatedAt,
                     evidence!.MemoryId, WriteSkipAsync, cancellationToken))
        {
            return (MapInsight(insight), ConversationInsightSkipOutcome.ClaimUnavailable);
        }

        await transaction.CommitAsync(cancellationToken);
        return (MapInsight(insight), ConversationInsightSkipOutcome.Applied);

        async Task WriteSkipAsync(CancellationToken token)
        {
            insight.PromotionStatus = ConversationPromotionStatus.Skipped;
            insight.GovernanceReason = string.IsNullOrWhiteSpace(request.Reason) ? "Skipped by governance." : request.Reason.Trim();
            insight.GovernanceRunId = request.GovernanceRunId?.Trim() ?? string.Empty;
            insight.GovernanceUpdatedAt = clock.UtcNow;
            insight.Error = insight.GovernanceReason;
            insight.UpdatedAt = clock.UtcNow;
            if (evidence is not null)
            {
                // The validated insight is untracked, so stale tracked state cannot substitute for the locked evidence.
                var changed = await ApplyInsightActorScope(dbContext.ConversationInsights, actor)
                    .Where(row => row.Id == insight.Id && row.UpdatedAt == initialUpdatedAt &&
                        row.PromotionStatus == initialStatus && ProjectContext.Matches(row.ProjectId, insight.ProjectId))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(row => row.PromotionStatus, insight.PromotionStatus)
                        .SetProperty(row => row.GovernanceReason, insight.GovernanceReason)
                        .SetProperty(row => row.GovernanceRunId, insight.GovernanceRunId)
                        .SetProperty(row => row.GovernanceUpdatedAt, insight.GovernanceUpdatedAt)
                        .SetProperty(row => row.Error, insight.Error)
                        .SetProperty(row => row.UpdatedAt, insight.UpdatedAt), token);
                if (changed != 1)
                    throw new InvalidOperationException("The insight changed before the guarded skip was committed.");
            }

            await AddInsightGovernanceAuditAsync(insight, "Skip", token);
            await dbContext.SaveChangesAsync(token);
        }
    }

    private async Task<bool> HasCurrentSkipEvidenceAsync(ContextHubRequestActor actor, ConversationInsight insight,
        ConversationInsightSemanticEvidence evidence, CancellationToken cancellationToken)
    {
        var deferredSkip = evidence.DeferredEvidenceHash is not null;
        if (actor.TenantId is not { } tenantId || actor.UserId is not { } userId ||
            !ProjectContext.Matches(insight.ProjectId, evidence.ProjectId) || insight.UpdatedAt != evidence.InsightUpdatedAt ||
            !CanSkipFromStatus(actor, insight.PromotionStatus, deferredSkip) ||
            GovernanceEvidenceFingerprint.IsProtectedInsight(insight) || insight.Confidence < evidence.MinimumConfidence ||
            !await dbContext.LockMemoryEvidenceAsync(evidence.MemoryId, tenantId, userId, insight.ProjectId, cancellationToken))
        {
            return false;
        }

        if (deferredSkip)
        {
            var current = await GovernanceEvidenceFingerprint.ReadChangedDeferredInsightEvidenceAsync(
                dbContext, actor, insight, clock.UtcNow, cancellationToken);
            return current is { } match && match.MemoryId == evidence.MemoryId &&
                string.Equals(match.Hash, evidence.DeferredEvidenceHash, StringComparison.Ordinal);
        }

        var exactIds = await GovernanceEvidenceFingerprint.FindCurrentExactMemoryIdsAsync(
            dbContext, actor, insight, clock.UtcNow, cancellationToken);
        return exactIds.Length == 1 && exactIds[0] == evidence.MemoryId;
    }

    private static bool CanSkipFromStatus(ContextHubRequestActor actor, ConversationPromotionStatus status, bool deferredSkip)
        => deferredSkip
            ? status == ConversationPromotionStatus.Deferred && actor.IsAdmin && actor.HasScope(SecurityScopes.ScheduledGovernance)
            : status is ConversationPromotionStatus.Pending or ConversationPromotionStatus.Failed;

    public async Task<ConversationInsightResult> SetInsightDispositionAsync(ConversationInsightDispositionRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ValidateGovernanceRunId(request.GovernanceRunId);
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new InvalidOperationException("A governance reason is required for deferred, user-decision, or host-blocked insights.");
        }

        await using var transaction = await dbContext.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var insight = await LoadGovernableInsightAsync(request.InsightId, actor, cancellationToken);
        ActorAuthorization.EnsureProjectAllowed(actor, insight.ProjectId, write: true);
        if (request.ExpectedPromotionStatus.HasValue &&
            insight.PromotionStatus != request.ExpectedPromotionStatus.Value)
        {
            throw new InvalidOperationException(
                $"Conversation insight '{insight.Id}' changed from expected governance state '{request.ExpectedPromotionStatus.Value}' to '{insight.PromotionStatus}'. Re-review before applying a disposition.");
        }
        if (request.ExpectedUpdatedAt is { } expectedUpdatedAt && insight.UpdatedAt != expectedUpdatedAt)
        {
            throw new InvalidOperationException(
                $"Conversation insight '{insight.Id}' was updated after the expected version. Re-review before applying a disposition.");
        }
        if (insight.PromotionStatus is ConversationPromotionStatus.Promoted or ConversationPromotionStatus.Skipped)
        {
            await transaction.CommitAsync(cancellationToken);
            return MapInsight(insight);
        }

        var status = request.Disposition switch
        {
            ConversationInsightDisposition.Deferred => ConversationPromotionStatus.Deferred,
            ConversationInsightDisposition.RequiresUserDecision => ConversationPromotionStatus.RequiresUserDecision,
            ConversationInsightDisposition.HostBlocked => ConversationPromotionStatus.HostBlocked,
            _ => throw new InvalidOperationException("Unsupported conversation insight disposition.")
        };
        var reason = request.Reason.Trim();
        var runId = request.GovernanceRunId?.Trim() ?? string.Empty;
        if (insight.PromotionStatus == status &&
            string.Equals(insight.GovernanceReason, reason, StringComparison.Ordinal) &&
            string.Equals(insight.GovernanceRunId, runId, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken);
            return MapInsight(insight);
        }

        var now = clock.UtcNow;
        insight.PromotionStatus = status;
        insight.GovernanceReason = reason;
        insight.GovernanceRunId = runId;
        insight.GovernanceUpdatedAt = now;
        insight.Error = reason;
        ApplyExceptionObservability(
            insight,
            status,
            request.BlockingLayer,
            request.ReasonClass,
            request.RelatedTool,
            now);
        insight.UpdatedAt = now;
        insight.GovernancePolicyVersion = GovernanceEvidenceFingerprint.PolicyVersion;
        var (tenantId, ownerUserId) = RequireInsightIdentity(insight);
        insight.GovernanceEvidenceFingerprint = await GovernanceEvidenceFingerprint.BuildAsync(
            dbContext, insight.ProjectId, tenantId, ownerUserId,
            insight.PromotedMemoryId, null, insight.Id,
            GovernanceEvidenceFingerprint.InsightPayload(insight), cancellationToken,
            [insight.Id.ToString("D"), insight.Title],
            insight.Title,
            insight.Summary);
        await AddInsightGovernanceAuditAsync(insight, request.Disposition.ToString(), cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return MapInsight(insight);
    }

    public async Task<IReadOnlyList<ConversationCheckpointSearchResult>> SearchCheckpointsAsync(ConversationCheckpointSearchRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.MemoryRead);
        var query = ApplyCheckpointActorScope(dbContext.ConversationCheckpoints.AsNoTracking(), actor);
        if (actor.AllowedProjectIds.Count > 0)
        {
            query = query.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
        }

        if (!string.IsNullOrWhiteSpace(request.ProjectId))
        {
            var projectId = ProjectContext.Normalize(request.ProjectId);
            ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: false);
            query = query.Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, projectId));
        }

        if (!string.IsNullOrWhiteSpace(request.ConversationId))
        {
            query = query.Where(x => x.ConversationId == request.ConversationId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(request.Query))
        {
            var term = request.Query.Trim().ToLower();
            query = query.Where(x =>
                x.ShortExcerpt.ToLower().Contains(term) ||
                x.UserMessageSummary.ToLower().Contains(term) ||
                x.AgentMessageSummary.ToLower().Contains(term) ||
                x.SessionSummary.ToLower().Contains(term) ||
                x.SourceRef.ToLower().Contains(term));
        }

        var checkpoints = await query
            .OrderByDescending(x => x.CreatedAt)
            .Take(Math.Clamp(request.Limit, 1, 100))
            .ToListAsync(cancellationToken);

        var results = new List<ConversationCheckpointSearchResult>(checkpoints.Count);
        foreach (var checkpoint in checkpoints)
        {
            var insightsQuery = ApplyInsightActorScope(dbContext.ConversationInsights.AsNoTracking(), actor)
                .Where(x => x.CheckpointId == checkpoint.Id);
            if (actor.AllowedProjectIds.Count > 0)
            {
                insightsQuery = insightsQuery.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
            }

            var insights = await insightsQuery
                .AsNoTracking()
                .OrderByDescending(x => x.UpdatedAt)
                .ToListAsync(cancellationToken);
            var pipelineStatus = DeterminePipelineStatus(
                checkpoint,
                null,
                null,
                insights);
            var promoted = insights.FirstOrDefault(x => x.PromotionStatus == ConversationPromotionStatus.Promoted);
            var failed = insights.FirstOrDefault(x => x.PromotionStatus == ConversationPromotionStatus.Failed);

            results.Add(new ConversationCheckpointSearchResult(
                checkpoint.Id,
                checkpoint.SessionId,
                checkpoint.ConversationId,
                checkpoint.TurnId,
                checkpoint.ProjectId,
                checkpoint.ProjectName,
                checkpoint.TaskId,
                checkpoint.SourceSystem,
                checkpoint.EventType,
                checkpoint.SourceKind,
                checkpoint.SourceRef,
                checkpoint.ShortExcerpt,
                checkpoint.CreatedAt,
                pipelineStatus,
                insights.Count,
                promoted?.PromotionStatus ?? failed?.PromotionStatus ?? insights.FirstOrDefault()?.PromotionStatus,
                promoted?.PromotedMemoryId,
                failed?.Error ?? string.Empty));
        }

        return results;
    }

    public async Task<ConversationPipelineStatusResult?> GetPipelineStatusAsync(Guid checkpointId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.MemoryRead);
        var checkpoint = await LoadCheckpointForReadAsync(checkpointId, cancellationToken);
        if (checkpoint is null)
        {
            return null;
        }

        return await BuildPipelineStatusAsync(checkpoint, cancellationToken);
    }

    public async Task<ConversationPipelineStatusResult> ProcessCheckpointNowAsync(Guid checkpointId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.MemoryWrite);
        var checkpoint = await LoadCheckpointForReadAsync(checkpointId, cancellationToken)
            ?? throw new InvalidOperationException($"Conversation checkpoint '{checkpointId}' was not found.");

        ActorAuthorization.EnsureProjectAllowed(actor, checkpoint.ProjectId, write: true);
        await ProcessCheckpointCoreAsync(checkpoint, cancellationToken);
        return await BuildPipelineStatusAsync(checkpoint, cancellationToken);
    }

    public async Task<ConversationPromotionRetryResult> RetryPromotionAsync(ConversationPromotionRetryRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.MemoryWrite);
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.MemoryRead);
        if (string.IsNullOrWhiteSpace(request.ConversationId) && string.IsNullOrWhiteSpace(request.ProjectId))
        {
            throw new InvalidOperationException("ConversationId or ProjectId is required for a scoped promotion retry.");
        }

        var normalizedProjectId = string.IsNullOrWhiteSpace(request.ProjectId)
            ? null
            : ProjectContext.Normalize(request.ProjectId);
        if (normalizedProjectId is not null)
        {
            ActorAuthorization.EnsureProjectAllowed(actor, normalizedProjectId, write: true);
        }

        await PromotePendingInsightsAsync(request.ConversationId, normalizedProjectId, cancellationToken);
        var status = await GetAutomationStatusAsync(cancellationToken);
        return new ConversationPromotionRetryResult(request.ConversationId, request.ProjectId, status);
    }

    public async Task<ConversationAutomationStatusResult> GetAutomationStatusAsync(CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.MemoryRead);
        var since = clock.UtcNow.AddHours(-24);
        var checkpointQuery = ApplyCheckpointActorScope(dbContext.ConversationCheckpoints.AsNoTracking(), actor);
        var insightQuery = ApplyInsightActorScope(dbContext.ConversationInsights.AsNoTracking(), actor);
        var jobQuery = ApplyJobActorScope(dbContext.MemoryJobs.AsNoTracking(), actor);
        if (actor.AllowedProjectIds.Count > 0)
        {
            checkpointQuery = checkpointQuery.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
            insightQuery = insightQuery.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
            jobQuery = jobQuery.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
        }

        var recentCheckpoints = await checkpointQuery.CountAsync(x => x.CreatedAt >= since, cancellationToken);
        var pendingInsights = await insightQuery.CountAsync(x => x.PromotionStatus == ConversationPromotionStatus.Pending, cancellationToken);
        var pendingPromotions = await jobQuery.CountAsync(
            x => x.JobType == MemoryJobType.PromoteConversationInsights &&
                 (x.Status == MemoryJobStatus.Pending || x.Status == MemoryJobStatus.Running),
            cancellationToken);
        var lastPromotionError = await jobQuery
            .Where(x => x.JobType == MemoryJobType.PromoteConversationInsights && x.Status == MemoryJobStatus.Failed)
            .OrderByDescending(x => x.CompletedAt ?? x.CreatedAt)
            .Select(x => x.Error)
            .FirstOrDefaultAsync(cancellationToken);

        return new ConversationAutomationStatusResult(
            recentCheckpoints,
            pendingInsights,
            pendingPromotions,
            lastPromotionError ?? string.Empty);
    }

    public async Task ProcessCheckpointJobAsync(Guid checkpointId, CancellationToken cancellationToken)
    {
        var caller = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(caller, SecurityScopes.MemoryWrite);
        if (!caller.IsServiceActor)
        {
            throw new UnauthorizedAccessException("Conversation checkpoint jobs require an internal service actor.");
        }

        var checkpoint = await ApplyCheckpointActorScope(dbContext.ConversationCheckpoints, caller)
            .Include(x => x.Session)
            .FirstOrDefaultAsync(x => x.Id == checkpointId, cancellationToken)
            ?? throw new InvalidOperationException($"Conversation checkpoint '{checkpointId}' was not found.");

        var serviceActor = BuildAutomationActor(checkpoint.TenantId, checkpoint.OwnerUserId, checkpoint.ProjectId);
        var previousActor = caller;
        actorAccessor.Current = serviceActor;
        try
        {
            await ProcessCheckpointCoreAsync(checkpoint, cancellationToken);
        }
        finally
        {
            actorAccessor.Current = previousActor;
        }
    }

    private async Task ProcessCheckpointCoreAsync(ConversationCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        var (tenantId, ownerUserId) = RequireCheckpointIdentity(checkpoint);
        var behavior = await behaviorSettingsAccessor.GetCurrentAsync(cancellationToken);
        var toolCalls = DeserializeToolCalls(checkpoint.ToolCallsJson);
        var candidates = ConversationInsightClassifier.Extract(
            checkpoint,
            toolCalls,
            behavior.ExcerptMaxLength);

        var dedupKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            var candidateProjectId = ProjectContext.Normalize(candidate.ProjectId, checkpoint.ProjectId);
            EnsureCheckpointCandidateProject(checkpoint, candidateProjectId);
            if (!actorAccessor.Current.IsServiceActor)
            {
                ActorAuthorization.EnsureProjectAllowed(actorAccessor.Current, candidateProjectId, write: true);
            }

            var dedupKey = BuildInsightDedupKey(checkpoint, candidate, candidateProjectId);
            if (!dedupKeys.Add(dedupKey))
            {
                continue;
            }

            var exists = await ApplyInsightActorScope(dbContext.ConversationInsights.AsNoTracking(), actorAccessor.Current)
                .AnyAsync(x => x.DedupKey == dedupKey, cancellationToken);
            if (exists)
            {
                continue;
            }

            await dbContext.ConversationInsights.AddAsync(new ConversationInsight
            {
                SessionId = checkpoint.SessionId,
                CheckpointId = checkpoint.Id,
                TenantId = tenantId,
                OwnerUserId = ownerUserId,
                ConversationId = checkpoint.ConversationId,
                TurnId = checkpoint.TurnId,
                ProjectId = candidateProjectId,
                ProjectName = candidate.ProjectName,
                TaskId = checkpoint.TaskId,
                SourceSystem = checkpoint.SourceSystem,
                SourceKind = checkpoint.SourceKind,
                InsightType = candidate.InsightType,
                Title = candidate.Title,
                Content = candidate.Content,
                Summary = candidate.Summary,
                SourceRef = candidate.SourceRef,
                Tags = candidate.Tags.ToArray(),
                Importance = candidate.Importance,
                Confidence = candidate.Confidence,
                DedupKey = dedupKey,
                PromotionStatus = ConversationPromotionStatus.Pending,
                MetadataJson = candidate.MetadataJson,
                CreatedAt = clock.UtcNow,
                UpdatedAt = clock.UtcNow
            }, cancellationToken);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        if (ShouldEnqueuePromotion(checkpoint.EventType))
        {
            var candidateProjects = candidates
                .Select(x => ProjectContext.Normalize(x.ProjectId, checkpoint.ProjectId))
                .Append(checkpoint.ProjectId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (var candidateProjectId in candidateProjects)
            {
                var previousActor = actorAccessor.Current;
                actorAccessor.Current = BuildAutomationActor(tenantId, ownerUserId, candidateProjectId);
                try
                {
                    await EnqueuePromotionJobIfNeededAsync(checkpoint.ConversationId, candidateProjectId, cancellationToken);
                }
                finally
                {
                    actorAccessor.Current = previousActor;
                }
            }
        }
    }

    public async Task PromotePendingInsightsAsync(string? conversationId, string? projectId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureAdminOrScopeAllowed(actor, SecurityScopes.MemoryWrite);
        if (string.IsNullOrWhiteSpace(conversationId) && string.IsNullOrWhiteSpace(projectId))
        {
            throw new InvalidOperationException("ConversationId or ProjectId is required for a scoped promotion run.");
        }

        var normalizedConversationId = string.IsNullOrWhiteSpace(conversationId) ? null : conversationId.Trim();
        var normalizedProjectId = string.IsNullOrWhiteSpace(projectId) ? null : ProjectContext.Normalize(projectId);
        if (normalizedProjectId is not null)
        {
            ActorAuthorization.EnsureProjectAllowed(actor, normalizedProjectId, write: true);
        }

        var query = ChatGptProposalService.ExcludeProposals(
                ApplyInsightActorScope(dbContext.ConversationInsights, actor))
            .Where(x => x.PromotionStatus == ConversationPromotionStatus.Pending)
            .OrderBy(x => x.CreatedAt)
            .AsQueryable();

        if (normalizedConversationId is not null)
        {
            query = query.Where(x => x.ConversationId == normalizedConversationId);
        }

        if (normalizedProjectId is not null)
        {
            query = query.Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, normalizedProjectId));
        }
        else if (actor.AllowedProjectIds.Count > 0)
        {
            query = query.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
        }

        var itemIds = await query
            .AsNoTracking()
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
        foreach (var itemId in itemIds)
        {
            await using var transaction = await dbContext.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken);
            var item = await ChatGptProposalService.ExcludeProposals(
                    ApplyInsightActorScope(dbContext.ConversationInsights, actor))
                .FirstOrDefaultAsync(
                    x => x.Id == itemId && x.PromotionStatus == ConversationPromotionStatus.Pending,
                    cancellationToken);
            if (item is null)
            {
                await transaction.CommitAsync(cancellationToken);
                continue;
            }

            ActorAuthorization.EnsureProjectAllowed(actor, item.ProjectId, write: true);
            var previousActor = actorAccessor.Current;
            actorAccessor.Current = BuildAutomationActor(item);
            try
            {
                if (item.InsightType == ConversationInsightType.PreferenceCandidate)
                {
                    var preferenceResult = await memoryService.UpsertUserPreferenceAsync(
                        new UserPreferenceUpsertRequest(
                            Key: $"conversation-auto:{item.DedupKey[..Math.Min(24, item.DedupKey.Length)]}",
                            Kind: InferPreferenceKind(item),
                            Title: item.Title,
                            Content: item.Content,
                            Rationale: item.Summary,
                            Tags: item.Tags.Append("conversation-auto").Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                            Importance: item.Importance,
                            Confidence: item.Confidence),
                        cancellationToken);

                    item.PromotedMemoryId = preferenceResult.Id;
                }
                else
                {
                    var document = await memoryService.UpsertAsync(
                        new MemoryUpsertRequest(
                            ExternalKey: $"conversation-insight:{item.DedupKey}",
                            Scope: item.InsightType == ConversationInsightType.Episode && !string.IsNullOrWhiteSpace(item.TaskId)
                                ? MemoryScope.Task
                                : MemoryScope.Project,
                            MemoryType: ToMemoryType(item.InsightType),
                            Title: item.Title,
                            Content: item.Content,
                            Summary: item.Summary,
                            SourceType: item.SourceRef.StartsWith("tool:", StringComparison.OrdinalIgnoreCase)
                                ? "conversation-tool-call"
                                : "conversation-auto",
                            SourceRef: item.SourceRef,
                            Tags: item.Tags.Append("conversation-auto").Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                            Importance: item.Importance,
                            Confidence: item.Confidence,
                            MetadataJson: item.MetadataJson,
                            ProjectId: item.ProjectId),
                        cancellationToken);

                    item.PromotedMemoryId = document.Id;
                }

                item.PromotionStatus = ConversationPromotionStatus.Promoted;
                item.Error = string.Empty;
            }
            catch (Exception ex)
            {
                item.PromotionStatus = ConversationPromotionStatus.Failed;
                item.Error = ex.ToString();
            }
            finally
            {
                actorAccessor.Current = previousActor;
            }

            item.UpdatedAt = clock.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    private async Task EnqueuePromotionJobIfNeededAsync(string conversationId, string projectId, CancellationToken cancellationToken)
    {
        var normalizedConversationId = conversationId.Trim();
        var normalizedProjectId = ProjectContext.Normalize(projectId);
        var actor = actorAccessor.Current;
        var predecessorId = (Guid?)null;

        for (var attempt = 0; attempt < 16; attempt++)
        {
            if (await HasPendingPromotionJobAsync(normalizedConversationId, normalizedProjectId, cancellationToken))
            {
                return;
            }

            var jobId = BuildPromotionJobId(
                actor,
                normalizedConversationId,
                normalizedProjectId,
                predecessorId);
            var existing = await ApplyJobActorScope(dbContext.MemoryJobs.AsNoTracking(), actor)
                .FirstOrDefaultAsync(x => x.Id == jobId, cancellationToken);

            if (existing is not null)
            {
                EnsureMatchingPromotionJob(existing, actor, normalizedConversationId, normalizedProjectId);
                if (IsActivePromotionJob(existing))
                {
                    return;
                }

                predecessorId = existing.Id;
                continue;
            }

            var job = new MemoryJob
            {
                Id = jobId,
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = normalizedProjectId,
                JobType = MemoryJobType.PromoteConversationInsights,
                Status = MemoryJobStatus.Pending,
                PayloadJson = JsonSerializer.Serialize(
                    new ConversationPromotionJobPayload(normalizedConversationId, normalizedProjectId),
                    JsonOptions),
                CreatedAt = clock.UtcNow
            };

            try
            {
                await jobQueue.EnqueueAsync(job, cancellationToken);
                return;
            }
            catch (DbUpdateException)
            {
                // A concurrent caller may have reserved the same deterministic ID.
                // Only an equivalent active promotion job is a safe replay; every
                // other collision remains an error so we never broaden the job scope.
                dbContext.ClearTrackedChanges();
                var winner = await ApplyJobActorScope(dbContext.MemoryJobs.AsNoTracking(), actor)
                    .FirstOrDefaultAsync(x => x.Id == jobId, cancellationToken);
                if (winner is null)
                {
                    throw;
                }

                EnsureMatchingPromotionJob(winner, actor, normalizedConversationId, normalizedProjectId);
                if (IsActivePromotionJob(winner))
                {
                    return;
                }

                predecessorId = winner.Id;
            }
        }

        throw new InvalidOperationException(
            $"Could not reserve a promotion job for conversation '{normalizedConversationId}' after the bounded idempotency chain.");
    }

    private static bool IsActivePromotionJob(MemoryJob job)
        => job.Status is MemoryJobStatus.Pending or MemoryJobStatus.Running;

    private static void EnsureMatchingPromotionJob(
        MemoryJob job,
        ContextHubRequestActor actor,
        string conversationId,
        string projectId)
    {
        if (job.JobType != MemoryJobType.PromoteConversationInsights ||
            job.TenantId != actor.TenantId ||
            job.OwnerUserId != actor.UserId ||
            !ProjectContext.Matches(job.ProjectId, projectId))
        {
            throw new InvalidOperationException(
                $"Promotion job idempotency reservation '{job.Id}' collided with an unrelated job.");
        }

        var payload = TryDeserialize<ConversationPromotionJobPayload>(job.PayloadJson);
        if (payload is null ||
            !string.Equals(payload.ConversationId, conversationId, StringComparison.Ordinal) ||
            !ProjectContext.Matches(ProjectContext.Normalize(payload.ProjectId), projectId))
        {
            throw new InvalidOperationException(
                $"Promotion job idempotency reservation '{job.Id}' has an invalid or mismatched payload.");
        }
    }

    private static Guid BuildPromotionJobId(
        ContextHubRequestActor actor,
        string conversationId,
        string projectId,
        Guid? predecessorId)
    {
        var digest = Hash(
            "conversation-promotion-job-v1",
            actor.TenantId?.ToString("D") ?? string.Empty,
            actor.UserId?.ToString("D") ?? string.Empty,
            projectId,
            conversationId,
            predecessorId?.ToString("D") ?? "root");
        return Guid.ParseExact(
            $"{digest[..8]}-{digest[8..12]}-{digest[12..16]}-{digest[16..20]}-{digest[20..32]}",
            "D");
    }

    private async Task<ConversationInsight> LoadGovernableInsightAsync(Guid insightId, ContextHubRequestActor actor,
        CancellationToken cancellationToken, bool track = true)
    {
        var query = ApplyInsightActorScope(dbContext.ConversationInsights, actor);
        if (actor.AllowedProjectIds.Count > 0)
        {
            query = query.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
        }

        var insight = await (track ? query : query.AsNoTracking())
            .FirstOrDefaultAsync(x => x.Id == insightId, cancellationToken)
            ?? throw new InvalidOperationException($"Conversation insight '{insightId}' was not found.");
        if (insight.Tags.Contains("chatgpt-proposal", StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("ChatGPT proposals must be governed through the proposal lifecycle tools.");
        }

        return insight;
    }

    private static IQueryable<ConversationSession> ApplySessionActorScope(
        IQueryable<ConversationSession> query,
        ContextHubRequestActor actor)
        => actor.HasUser
            ? query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : query.Where(_ => false);

    private static IQueryable<ConversationCheckpoint> ApplyCheckpointActorScope(
        IQueryable<ConversationCheckpoint> query,
        ContextHubRequestActor actor)
        => actor.HasUser
            ? query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : query.Where(_ => false);

    private static IQueryable<ConversationInsight> ApplyInsightActorScope(
        IQueryable<ConversationInsight> query,
        ContextHubRequestActor actor)
        => actor.HasUser
            ? query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : query.Where(_ => false);

    private static IQueryable<MemoryJob> ApplyJobActorScope(
        IQueryable<MemoryJob> query,
        ContextHubRequestActor actor)
        => actor.HasUser
            ? query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId)
            : query.Where(_ => false);

    private static (Guid TenantId, Guid OwnerUserId) RequireActorIdentity(ContextHubRequestActor actor)
        => (
            actor.TenantId ?? throw new UnauthorizedAccessException("Conversation automation requires a tenant identity."),
            actor.UserId ?? throw new UnauthorizedAccessException("Conversation automation requires an owner identity."));

    private static ConversationInsightResult MapInsight(ConversationInsight x)
        => new(
            x.Id,
            x.SessionId,
            x.CheckpointId,
            x.ConversationId,
            x.TurnId,
            x.ProjectId,
            x.ProjectName,
            x.TaskId,
            x.SourceSystem,
            x.SourceKind,
            x.InsightType,
            x.Title,
            x.Content,
            x.Summary,
            x.SourceRef,
            x.Tags,
            x.Importance,
            x.Confidence,
            x.DedupKey,
            x.PromotionStatus,
            x.PromotedMemoryId,
            x.Error,
            x.CreatedAt,
            x.UpdatedAt)
        {
            GovernanceReason = x.GovernanceReason,
            GovernanceRunId = x.GovernanceRunId,
            GovernanceRetryCount = x.GovernanceRetryCount,
            GovernanceUpdatedAt = x.GovernanceUpdatedAt,
            GovernanceBlockedAt = x.GovernanceBlockedAt,
            GovernanceLastReevaluatedAt = x.GovernanceLastReevaluatedAt,
            GovernanceLastEvidenceChangedAt = x.GovernanceLastEvidenceChangedAt,
            GovernanceBlockingLayer = x.GovernanceBlockingLayer,
            GovernanceReasonClass = x.GovernanceReasonClass,
            GovernanceRelatedTool = x.GovernanceRelatedTool,
            GovernanceEvidenceChangedSinceBlock = x.GovernanceEvidenceChangedSinceBlock
        };

    private static void ApplyExceptionObservability(
        ConversationInsight insight,
        ConversationPromotionStatus status,
        string? blockingLayer,
        string? reasonClass,
        string? relatedTool,
        DateTimeOffset now)
    {
        insight.GovernanceLastReevaluatedAt = now;
        insight.GovernanceEvidenceChangedSinceBlock = false;
        insight.GovernanceLastEvidenceChangedAt = null;
        if (status != ConversationPromotionStatus.HostBlocked)
        {
            insight.GovernanceBlockedAt = null;
            insight.GovernanceBlockingLayer = string.Empty;
            insight.GovernanceReasonClass = string.Empty;
            insight.GovernanceRelatedTool = string.Empty;
            return;
        }

        insight.GovernanceBlockedAt ??= now;
        insight.GovernanceBlockingLayer = NormalizeTaxonomy(blockingLayer, "HostEnvironment");
        insight.GovernanceReasonClass = NormalizeTaxonomy(reasonClass, "HostCapabilityUnavailable");
        insight.GovernanceRelatedTool = NormalizeTaxonomy(relatedTool, string.Empty);
    }

    private static string NormalizeTaxonomy(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static (Guid TenantId, Guid OwnerUserId) RequireInsightIdentity(ConversationInsight insight)
        => (
            insight.TenantId ?? throw new InvalidOperationException("Conversation insight governance requires a tenant identity."),
            insight.OwnerUserId ?? throw new InvalidOperationException("Conversation insight governance requires an owner identity."));

    private static (Guid TenantId, Guid OwnerUserId) RequireCheckpointIdentity(ConversationCheckpoint checkpoint)
        => (
            checkpoint.TenantId ?? throw new InvalidOperationException("Conversation checkpoint processing requires a tenant identity."),
            checkpoint.OwnerUserId ?? throw new InvalidOperationException("Conversation checkpoint processing requires an owner identity."));

    private async ValueTask AddInsightGovernanceAuditAsync(ConversationInsight insight, string action, CancellationToken cancellationToken)
    {
        await dbContext.SecurityAuditEvents.AddAsync(new SecurityAuditEvent
        {
            TenantId = insight.TenantId,
            ActorUserId = actorAccessor.Current.UserId,
            EventType = SecurityAuditEventType.ConversationInsightGovernanceUpdated,
            Outcome = insight.PromotionStatus.ToString(),
            DetailsJson = JsonSerializer.Serialize(new
            {
                insightId = insight.Id,
                insight.ProjectId,
                action,
                governanceRunId = insight.GovernanceRunId,
                reason = insight.GovernanceReason,
                retryCount = insight.GovernanceRetryCount
            }, JsonOptions),
            CreatedAt = clock.UtcNow
        }, cancellationToken);
    }

    private static void ValidateGovernanceRunId(string? governanceRunId)
    {
        if (governanceRunId?.Trim().Length > 128)
        {
            throw new InvalidOperationException("GovernanceRunId must not exceed 128 characters.");
        }
    }

    private static ContextHubRequestActor BuildAutomationActor(ConversationInsight item)
        => BuildAutomationActor(item.TenantId, item.OwnerUserId, item.ProjectId);

    private static ContextHubRequestActor BuildAutomationActor(
        Guid? tenantId,
        Guid? ownerUserId,
        string projectId)
    {
        if (!tenantId.HasValue || !ownerUserId.HasValue)
        {
            throw new InvalidOperationException("Conversation automation cannot run without a tenant/user owner.");
        }

        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new InvalidOperationException("Conversation automation cannot run without a project scope.");
        }

        return new ContextHubRequestActor(
            tenantId,
            ownerUserId,
            "conversation-automation",
            TenantUserRole.Member,
            [
                SecurityScopes.MemoryRead,
                SecurityScopes.MemoryWrite,
                SecurityScopes.PreferencesRead,
                SecurityScopes.PreferencesWrite
            ],
            [ProjectContext.Normalize(projectId)],
            IsAuthenticated: true,
            IsServiceActor: true);
    }

    private static bool ShouldScheduleAutomation(ConversationSourceKind sourceKind, InstanceBehaviorSettingsResult behavior)
    {
        if (!behavior.ConversationAutomationEnabled)
        {
            return false;
        }

        return sourceKind switch
        {
            ConversationSourceKind.HostEvent => behavior.HostEventIngestionEnabled,
            ConversationSourceKind.AgentSupplemental => behavior.AgentSupplementalIngestionEnabled,
            _ => false
        };
    }

    private static bool ShouldEnqueuePromotion(ConversationEventType eventType)
        => eventType is ConversationEventType.SessionCheckpoint or
                        ConversationEventType.Idle or
                        ConversationEventType.ProjectSwitched or
                        ConversationEventType.TaskSwitched;

    private static IReadOnlyList<string> BuildCandidateProjectIds(ConversationIngestRequest request, string effectiveProjectId)
    {
        return (request.ToolCalls ?? [])
            .Select(x => x.ProjectId)
            .Append(request.ProjectId)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => ProjectContext.Normalize(x, effectiveProjectId))
            .Append(effectiveProjectId)
            .Append(ProjectContext.UserProjectId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<string> BuildProjectHints(ConversationIngestRequest request)
    {
        return (request.ToolCalls ?? [])
            .Select(x => x.ProjectName)
            .Append(request.ProjectName)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void EnsureToolCallProjectGrants(
        IReadOnlyList<ConversationToolCallRequest>? toolCalls,
        string fallbackProjectId,
        ContextHubRequestActor actor)
    {
        foreach (var toolCall in toolCalls ?? [])
        {
            var projectId = ProjectContext.Normalize(toolCall.ProjectId, fallbackProjectId);
            ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: true);
        }
    }

    private static void EnsureCheckpointCandidateProject(
        ConversationCheckpoint checkpoint,
        string candidateProjectId)
    {
        RequireCheckpointIdentity(checkpoint);
        var metadata = TryDeserialize<ConversationCheckpointMetadata>(checkpoint.MetadataJson);
        var authorizedProjects = metadata?.CandidateProjectIds ?? [];
        if (!authorizedProjects.Any(projectId =>
                Memory.Application.ProjectContext.Matches(ProjectContext.Normalize(projectId, checkpoint.ProjectId), candidateProjectId)))
        {
            throw new UnauthorizedAccessException(
                $"Conversation checkpoint '{checkpoint.Id}' does not authorize candidate project '{candidateProjectId}'.");
        }
    }

    private static IReadOnlyList<ConversationToolCallRequest> DeserializeToolCalls(string toolCallsJson)
        => JsonSerializer.Deserialize<IReadOnlyList<ConversationToolCallRequest>>(toolCallsJson, JsonOptions) ?? [];

    private async Task<Guid?> FindExistingCheckpointJobIdAsync(Guid checkpointId, CancellationToken cancellationToken)
        => (await FindCheckpointJobAsync(checkpointId, cancellationToken))?.Id;

    private async Task<MemoryJob?> FindCheckpointJobAsync(Guid checkpointId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var jobs = await ApplyJobActorScope(dbContext.MemoryJobs.AsNoTracking(), actor)
            .Where(x => x.JobType == MemoryJobType.IngestConversation)
            .OrderByDescending(x => x.CreatedAt)
            .Take(1000)
            .ToListAsync(cancellationToken);

        foreach (var job in jobs)
        {
            var payload = TryDeserialize<ConversationCheckpointJobPayload>(job.PayloadJson);
            if (payload?.CheckpointId == checkpointId)
            {
                return job;
            }
        }

        return null;
    }

    private async Task<MemoryJob?> FindPromotionJobAsync(
        string conversationId,
        string projectId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var normalizedProjectId = ProjectContext.Normalize(projectId);
        var jobs = await ApplyJobActorScope(dbContext.MemoryJobs.AsNoTracking(), actor)
            .Where(x => x.JobType == MemoryJobType.PromoteConversationInsights)
            .Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, normalizedProjectId))
            .OrderByDescending(x => x.CreatedAt)
            .Take(1000)
            .ToListAsync(cancellationToken);

        foreach (var job in jobs)
        {
            var payload = TryDeserialize<ConversationPromotionJobPayload>(job.PayloadJson);
            if (payload is not null &&
                string.Equals(payload.ConversationId, conversationId, StringComparison.Ordinal) &&
                ProjectContext.Matches(ProjectContext.Normalize(payload.ProjectId), normalizedProjectId))
            {
                return job;
            }
        }

        return null;
    }

    private async Task<ConversationCheckpoint?> LoadCheckpointForReadAsync(Guid checkpointId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var query = ApplyCheckpointActorScope(dbContext.ConversationCheckpoints.AsNoTracking(), actor)
            .Where(x => x.Id == checkpointId);
        if (actor.AllowedProjectIds.Count > 0)
        {
            query = query.Where(x => Memory.Application.ProjectContext.IdentityKeys(actor.AllowedProjectIds).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
        }

        return await query.FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<ConversationPipelineStatusResult> BuildPipelineStatusAsync(ConversationCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        var ingestJob = await FindCheckpointJobAsync(checkpoint.Id, cancellationToken);
        var promotionJob = await FindPromotionJobAsync(checkpoint.ConversationId, checkpoint.ProjectId, cancellationToken);
        var insights = await ListInsightsAsync(
            new ConversationInsightListRequest(
                checkpoint.ProjectId,
                checkpoint.ConversationId,
                null,
                null,
                400),
            cancellationToken);
        insights = insights
            .Where(x => x.CheckpointId == checkpoint.Id)
            .OrderByDescending(x => x.UpdatedAt)
            .ToArray();

        return new ConversationPipelineStatusResult(
            checkpoint.Id,
            checkpoint.SessionId,
            checkpoint.ConversationId,
            checkpoint.TurnId,
            checkpoint.ProjectId,
            checkpoint.ProjectName,
            checkpoint.TaskId,
            checkpoint.SourceSystem,
            checkpoint.EventType,
            checkpoint.SourceKind,
            checkpoint.SourceRef,
            checkpoint.ShortExcerpt,
            checkpoint.CreatedAt,
            DeterminePipelineStatus(checkpoint, ingestJob, promotionJob, insights),
            ToPipelineJobResult(ingestJob),
            ToPipelineJobResult(promotionJob),
            insights);
    }

    private static ConversationPipelineJobResult? ToPipelineJobResult(MemoryJob? job)
        => job is null
            ? null
            : new ConversationPipelineJobResult(
                job.Id,
                job.JobType,
                job.Status,
                job.Error,
                job.CreatedAt,
                job.StartedAt,
                job.CompletedAt);

    private static string DeterminePipelineStatus(
        ConversationCheckpoint checkpoint,
        MemoryJob? ingestJob,
        MemoryJob? promotionJob,
        IReadOnlyList<ConversationInsight> insights)
        => DeterminePipelineStatus(
            checkpoint,
            ingestJob,
            promotionJob,
            insights.Select(x => (x.PromotionStatus, x.PromotedMemoryId, x.Error)).ToArray());

    private static string DeterminePipelineStatus(
        ConversationCheckpoint checkpoint,
        MemoryJob? ingestJob,
        MemoryJob? promotionJob,
        IReadOnlyList<ConversationInsightResult> insights)
        => DeterminePipelineStatus(
            checkpoint,
            ingestJob,
            promotionJob,
            insights.Select(x => (x.PromotionStatus, x.PromotedMemoryId, x.Error)).ToArray());

    private static string DeterminePipelineStatus(
        ConversationCheckpoint _,
        MemoryJob? ingestJob,
        MemoryJob? promotionJob,
        IReadOnlyList<(ConversationPromotionStatus PromotionStatus, Guid? PromotedMemoryId, string Error)> insights)
    {
        if (insights.Any(x => x.PromotionStatus == ConversationPromotionStatus.Promoted && x.PromotedMemoryId.HasValue))
        {
            return "promoted";
        }

        if (insights.Any(x => x.PromotionStatus == ConversationPromotionStatus.Failed))
        {
            return "promotion-failed";
        }

        if (promotionJob?.Status == MemoryJobStatus.Failed)
        {
            return "promotion-failed";
        }

        if (promotionJob?.Status is MemoryJobStatus.Pending or MemoryJobStatus.Running)
        {
            return "promotion-pending";
        }

        if (insights.Any(x => x.PromotionStatus == ConversationPromotionStatus.Pending))
        {
            return "insight-pending";
        }

        if (ingestJob?.Status == MemoryJobStatus.Failed)
        {
            return "ingest-failed";
        }

        if (ingestJob?.Status is MemoryJobStatus.Pending or MemoryJobStatus.Running)
        {
            return "ingest-pending";
        }

        return "checkpoint-only";
    }

    private async Task<bool> HasPendingPromotionJobAsync(
        string conversationId,
        string projectId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var jobs = await ApplyJobActorScope(dbContext.MemoryJobs.AsNoTracking(), actor)
            .Where(x => x.JobType == MemoryJobType.PromoteConversationInsights &&
                        (x.Status == MemoryJobStatus.Pending || x.Status == MemoryJobStatus.Running) &&
                        Memory.Application.ProjectContext.Matches(x.ProjectId, projectId))
            .ToListAsync(cancellationToken);

        foreach (var job in jobs)
        {
            var payload = TryDeserialize<ConversationPromotionJobPayload>(job.PayloadJson);
            if (payload is not null &&
                string.Equals(payload.ConversationId, conversationId, StringComparison.Ordinal) &&
                ProjectContext.Matches(ProjectContext.Normalize(payload.ProjectId), projectId))
            {
                return true;
            }
        }

        return false;
    }

    private static T? TryDeserialize<T>(string json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string BuildShortExcerpt(ConversationIngestRequest request, int maxLength)
    {
        var source = request.ShortExcerpt
            ?? request.SessionSummary
            ?? request.AgentMessageSummary
            ?? request.UserMessageSummary
            ?? request.SourceRef;
        return Truncate(source?.Trim() ?? string.Empty, maxLength);
    }

    private static string BuildInsightDedupKey(
        ConversationCheckpoint checkpoint,
        ConversationInsightCandidate candidate,
        string candidateProjectId)
        => Hash(
            "conversation-insight-v2",
            checkpoint.TenantId?.ToString("D") ?? string.Empty,
            checkpoint.OwnerUserId?.ToString("D") ?? string.Empty,
            checkpoint.SourceSystem,
            checkpoint.ConversationId,
            candidateProjectId,
            candidate.InsightType.ToString(),
            candidate.SourceRef,
            NormalizeForDedup(candidate.Title),
            NormalizeForDedup(candidate.Content));

    private static UserPreferenceKind InferPreferenceKind(ConversationInsight item)
    {
        var text = $"{item.Title} {item.Content} {item.Summary}".ToLowerInvariant();
        if (ContainsAny(text, "語言", "回覆", "風格", "trad", "中文", "english"))
        {
            return UserPreferenceKind.CommunicationStyle;
        }

        if (ContainsAny(text, "docker", "compose", "tool", "terminal", "cli", "vscode", "工具", "編輯器"))
        {
            return UserPreferenceKind.ToolingPreference;
        }

        if (ContainsAny(text, "禁止", "不要", "必須", "限制", "avoid", "must not"))
        {
            return UserPreferenceKind.Constraint;
        }

        return UserPreferenceKind.EngineeringPrinciple;
    }

    private static MemoryType ToMemoryType(ConversationInsightType value)
        => value switch
        {
            ConversationInsightType.Fact => MemoryType.Fact,
            ConversationInsightType.Decision => MemoryType.Decision,
            ConversationInsightType.Artifact => MemoryType.Artifact,
            ConversationInsightType.Episode => MemoryType.Episode,
            _ => MemoryType.Fact
        };

    private static string NormalizeText(string? value)
        => value?.Trim() ?? string.Empty;

    private static string NormalizeForDedup(string value)
        => string.Join(' ', value
            .Trim()
            .ToLowerInvariant()
            .Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength].TrimEnd();

    private static string Hash(params string[] values)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", values))));

    private static bool ContainsAny(string source, params string[] values)
        => values.Any(value => source.Contains(value, StringComparison.OrdinalIgnoreCase));

    private static void Validate(ConversationIngestRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ConversationId))
        {
            throw new InvalidOperationException("ConversationId is required.");
        }

        if (string.IsNullOrWhiteSpace(request.TurnId))
        {
            throw new InvalidOperationException("TurnId is required.");
        }

        if (string.IsNullOrWhiteSpace(request.SourceSystem))
        {
            throw new InvalidOperationException("SourceSystem is required.");
        }

        if (string.IsNullOrWhiteSpace(request.SourceRef))
        {
            throw new InvalidOperationException("SourceRef is required.");
        }
    }

    private sealed record ConversationCheckpointMetadata(
        IReadOnlyList<string> CandidateProjectIds,
        IReadOnlyList<string> ProjectHints);

    private sealed record ConversationCheckpointJobPayload(Guid CheckpointId);
    private sealed record ConversationPromotionJobPayload(string ConversationId, string ProjectId);
}

internal static class ConversationInsightClassifier
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<ConversationInsightCandidate> Extract(
        ConversationCheckpoint checkpoint,
        IReadOnlyList<ConversationToolCallRequest> toolCalls,
        int excerptMaxLength)
    {
        var candidates = new List<ConversationInsightCandidate>();

        var preference = TryBuildPreferenceCandidate(checkpoint);
        if (preference is not null)
        {
            candidates.Add(preference);
        }

        AddKnowledgeCandidate(candidates, checkpoint, checkpoint.AgentMessageSummary, excerptMaxLength, "agent-summary");
        if (checkpoint.EventType != ConversationEventType.TurnCompleted)
        {
            AddKnowledgeCandidate(candidates, checkpoint, checkpoint.SessionSummary, excerptMaxLength, "session-summary");
        }

        foreach (var toolCall in toolCalls)
        {
            var content = BuildToolCallContent(toolCall);
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            var toolProjectId = ProjectContext.Normalize(toolCall.ProjectId, checkpoint.ProjectId);
            var toolProjectName = string.IsNullOrWhiteSpace(toolCall.ProjectName) ? checkpoint.ProjectName : toolCall.ProjectName.Trim();
            candidates.Add(new ConversationInsightCandidate(
                toolProjectId,
                toolProjectName,
                ConversationInsightType.Episode,
                $"{toolCall.ToolName} {(toolCall.Success ? "completed" : "failed")}",
                content,
                Truncate(toolCall.OutputSummary ?? toolCall.InputSummary ?? toolCall.ToolName, excerptMaxLength),
                toolCall.SourceRef?.Trim() ?? $"tool:{toolCall.ToolName}",
                ["conversation-auto", "tool-call", $"tool:{toolCall.ToolName}"],
                0.72m,
                toolCall.Success ? 0.86m : 0.8m,
                JsonSerializer.Serialize(new { toolCall.ToolName, toolCall.Success }, JsonOptions)));
        }

        return candidates;
    }

    private static ConversationInsightCandidate? TryBuildPreferenceCandidate(ConversationCheckpoint checkpoint)
    {
        var text = checkpoint.UserMessageSummary;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var normalized = text.ToLowerInvariant();
        if (!ContainsAny(normalized,
                "偏好", "希望", "要求", "習慣", "固定", "回覆", "語言",
                "prefer", "preferred", "always", "must", "should use"))
        {
            return null;
        }

        return new ConversationInsightCandidate(
            ProjectContext.UserProjectId,
            "User Preferences",
            ConversationInsightType.PreferenceCandidate,
            BuildTitle(text, "User preference"),
            text.Trim(),
            Truncate(text.Trim(), 240),
            checkpoint.SourceRef,
            ["conversation-auto", "user-preference-candidate"],
            0.9m,
            0.85m,
            JsonSerializer.Serialize(new { origin = "user-message-summary" }, JsonOptions));
    }

    private static void AddKnowledgeCandidate(
        List<ConversationInsightCandidate> candidates,
        ConversationCheckpoint checkpoint,
        string text,
        int excerptMaxLength,
        string origin)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (!TryResolveInsightType(text, out var insightType))
        {
            return;
        }

        candidates.Add(new ConversationInsightCandidate(
            checkpoint.ProjectId,
            checkpoint.ProjectName,
            insightType,
            BuildTitle(text, insightType.ToString()),
            text.Trim(),
            Truncate(text.Trim(), excerptMaxLength),
            checkpoint.SourceRef,
            ["conversation-auto", origin, insightType.ToString().ToLowerInvariant()],
            insightType == ConversationInsightType.Decision ? 0.86m : 0.78m,
            insightType == ConversationInsightType.Decision ? 0.82m : 0.76m,
            JsonSerializer.Serialize(new { origin }, JsonOptions)));
    }

    private static bool TryResolveInsightType(string text, out ConversationInsightType insightType)
    {
        var normalized = text.ToLowerInvariant();
        if (ContainsAny(normalized, "決定", "決策", "採用", "改用", "選擇", "統一", "decide", "decision", "adopt", "switch to"))
        {
            insightType = ConversationInsightType.Decision;
            return true;
        }

        if (ContainsAny(normalized, "script", "compose", "migration", "api", "dashboard", "ui", "程式", "實作", "功能", "修正", "檔案"))
        {
            insightType = ConversationInsightType.Artifact;
            return true;
        }

        if (ContainsAny(normalized, "架構", "設定", "流程", "用途", "規則", "支援", "現況", "責任", "方式", "ability", "supports", "architecture"))
        {
            insightType = ConversationInsightType.Fact;
            return true;
        }

        insightType = default;
        return false;
    }

    private static string BuildToolCallContent(ConversationToolCallRequest toolCall)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(toolCall.InputSummary))
        {
            parts.Add($"Input: {toolCall.InputSummary.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(toolCall.OutputSummary))
        {
            parts.Add($"Output: {toolCall.OutputSummary.Trim()}");
        }

        return string.Join(Environment.NewLine, parts);
    }

    private static string BuildTitle(string text, string fallback)
    {
        var candidate = text.Trim()
            .Split(['。', '.', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return fallback;
        }

        return candidate.Length <= 80 ? candidate : candidate[..80].TrimEnd();
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength].TrimEnd();

    private static bool ContainsAny(string source, params string[] values)
        => values.Any(value => source.Contains(value, StringComparison.OrdinalIgnoreCase));
}

internal sealed record ConversationInsightCandidate(
    string ProjectId,
    string ProjectName,
    ConversationInsightType InsightType,
    string Title,
    string Content,
    string Summary,
    string SourceRef,
    IReadOnlyList<string> Tags,
    decimal Importance,
    decimal Confidence,
    string MetadataJson);
