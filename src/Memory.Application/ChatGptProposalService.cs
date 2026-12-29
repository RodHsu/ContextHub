using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Memory.Application;

public sealed class ChatGptProposalService(
    IApplicationDbContext dbContext,
    IMemoryService memoryService,
    IProjectInformationService projectInformationService,
    IProjectArtifactExchangeService artifactExchangeService,
    IManagedFileService managedFileService,
    IProjectDiscussionService projectDiscussionService,
    ISuggestedActionService suggestedActionService,
    IRequestActorAccessor actorAccessor,
    IClock clock,
    ILogger<ChatGptProposalService> logger,
    Func<IWorkItemProposalWorkflow>? workItemWorkflow = null,
    Func<IMemoryEditProposalWorkflow>? memoryEditWorkflow = null) : IChatGptProposalService
{
    public const string SourceSystem = "chatgpt-mcp-gateway";
    private const string ProposalTag = "chatgpt-proposal";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions StrictJsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly HashSet<string> SupportedProposalTools = new(StringComparer.Ordinal)
    {
        "memory_upsert",
        "memory_update",
        "memory_archive",
        "memory_move",
        "memory_delete",
        "project_cleanup_apply",
        "user_preference_upsert",
        "user_preference_archive",
        "suggested_action_accept",
        "suggested_action_dismiss",
        "promote_log_slice_to_memory",
        "project_artifact_publish",
        "managed_file_register",
        "project_information_upsert",
        "project_information_update_lifecycle",
        "project_hierarchy_set_children",
        "discussion_thread_archive",
        "project_work_item_archive",
        "enqueue_reindex"
    };

    public async Task<ChatGptProposalResult> CreateAsync(ChatGptProposalCreateRequest request, CancellationToken cancellationToken)
    {
        if (request.ToolName.Trim() == MemoryEditProposalContract.ToolName)
            return await RequireMemoryEditWorkflow().CreateAsync(request, cancellationToken);
        ValidateCreate(request);
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        var projectId = ProjectContext.Normalize(request.ProjectId);
        ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: true);

        request = NormalizeWorkItemCreate(request, actor, projectId);
        var now = clock.UtcNow;
        var conversationId = $"{SourceSystem}:{request.OAuthSubject.Trim()}:{projectId}";
        var governanceRunId = NormalizeGovernanceRunId(request.GovernanceRunId);
        var turnId = governanceRunId.Length == 0
            ? $"proposal:{Guid.NewGuid():N}"
            : $"governance:{Hash(governanceRunId)[..24]}";
        var dedupKey = governanceRunId.Length == 0
            ? Hash(SourceSystem, conversationId, turnId, request.ToolName.Trim(), projectId, request.PayloadJson.Trim())
            : Hash(SourceSystem, actor.TenantId?.ToString("D") ?? string.Empty, actor.UserId?.ToString("D") ?? string.Empty, governanceRunId, request.ToolName.Trim(), projectId, request.PayloadJson.Trim());
        if (governanceRunId.Length > 0)
        {
            var existing = await ApplyActorScope(
                    dbContext.ConversationInsights.AsNoTracking(), actor, [projectId])
                .Where(x => x.DedupKey == dedupKey)
                .FirstOrDefaultAsync(cancellationToken);
            if (existing is not null)
            {
                return ToResult(existing);
            }
        }
        var session = await dbContext.ConversationSessions.FirstOrDefaultAsync(
            x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId &&
                 x.SourceSystem == SourceSystem && x.ConversationId == conversationId,
            cancellationToken);

        if (session is null)
        {
            session = new ConversationSession
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ConversationId = conversationId,
                ProjectId = projectId,
                ProjectName = projectId,
                SourceSystem = SourceSystem,
                Status = "Active",
                LastTurnId = turnId,
                StartedAt = now,
                LastCheckpointAt = now,
                UpdatedAt = now
            };
            await dbContext.ConversationSessions.AddAsync(session, cancellationToken);
        }
        else
        {
            session.ProjectId = projectId;
            session.ProjectName = projectId;
            session.LastTurnId = turnId;
            session.LastCheckpointAt = now;
            session.UpdatedAt = now;
            session.TenantId ??= actor.TenantId;
            session.OwnerUserId ??= actor.UserId;
        }

        var payload = ParsePayload(request.PayloadJson);
        var metadataJson = JsonSerializer.Serialize(new
        {
            proposal = true,
            toolName = request.ToolName.Trim(),
            payload,
            oauthSubject = request.OAuthSubject.Trim(),
            oauthEmail = request.OAuthEmail.Trim(),
            oauthName = request.OAuthName.Trim(),
            governanceRunId,
            createdBy = actor.Username
        }, JsonOptions);
        var checkpoint = new ConversationCheckpoint
        {
            Session = session,
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ConversationId = conversationId,
            TurnId = turnId,
            ProjectId = projectId,
            ProjectName = projectId,
            SourceSystem = SourceSystem,
            EventType = ConversationEventType.SessionCheckpoint,
            SourceKind = ConversationSourceKind.AgentSupplemental,
            SourceRef = $"{SourceSystem}:{request.ToolName.Trim()}",
            AgentMessageSummary = request.Summary.Trim(),
            ShortExcerpt = Truncate(request.Summary.Trim(), 240),
            DedupKey = dedupKey,
            MetadataJson = metadataJson,
            CreatedAt = now
        };
        await dbContext.ConversationCheckpoints.AddAsync(checkpoint, cancellationToken);

        var insight = new ConversationInsight
        {
            Session = session,
            Checkpoint = checkpoint,
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ConversationId = conversationId,
            TurnId = turnId,
            ProjectId = projectId,
            ProjectName = projectId,
            SourceSystem = SourceSystem,
            SourceKind = ConversationSourceKind.AgentSupplemental,
            InsightType = ConversationInsightType.Artifact,
            Title = request.Title.Trim(),
            Content = request.PayloadJson.Trim(),
            Summary = request.Summary.Trim(),
            SourceRef = $"{SourceSystem}:{request.ToolName.Trim()}",
            Tags = [ProposalTag, $"tool:{request.ToolName.Trim()}"],
            Importance = 0.82m,
            Confidence = 0.78m,
            DedupKey = dedupKey,
            PromotionStatus = ConversationPromotionStatus.Pending,
            MetadataJson = metadataJson,
            CreatedAt = now,
            UpdatedAt = now
        };
        await dbContext.ConversationInsights.AddAsync(insight, cancellationToken);
        await AddLifecycleAuditAsync(insight, null, insight.PromotionStatus, "Create", cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResult(insight);
    }

    public async Task<IReadOnlyList<ChatGptProposalResult>> ListAsync(ChatGptProposalListRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);

        string[]? projectIds = null;

        if (!string.IsNullOrWhiteSpace(request.ProjectId))
        {
            var projectId = ProjectContext.Normalize(request.ProjectId);
            ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: false);
            projectIds = [projectId];
        }

        var query = ApplyActorScope(
            dbContext.ConversationInsights.AsNoTracking(), actor, projectIds, request.Status);
        if (request.ProposalId is { } proposalId)
            query = query.Where(row => row.Id == proposalId);

        var rows = await query
            .OrderByDescending(x => x.UpdatedAt)
            .ThenBy(x => x.Id)
            .Skip(Math.Max(0, request.Offset))
            .Take(Math.Clamp(request.Limit, 1, 200))
            .ToListAsync(cancellationToken);

        return rows.Select(ToResult).ToArray();
    }

    public async Task<ChatGptProposalResult> ApproveAsync(ChatGptProposalDecisionRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        var proposal = await LoadProposalForWriteAsync(request.ProposalId, actor, cancellationToken);
        ActorAuthorization.EnsureProjectAllowed(actor, proposal.ProjectId, write: true);
        if (IsMemoryEditProposal(proposal))
            return await RequireMemoryEditWorkflow().ApproveAsync(request, cancellationToken);
        if (IsWorkItemProposal(proposal))
            return await (workItemWorkflow?.Invoke() ?? throw new WorkItemProposalOutcomeUnknownException())
                .ApproveAsync(request, cancellationToken);
        if (proposal.PromotionStatus == ConversationPromotionStatus.Promoted)
        {
            return ToResult(proposal);
        }
        if (proposal.PromotionStatus != ConversationPromotionStatus.Pending)
        {
            throw new InvalidOperationException($"Proposal '{request.ProposalId}' is not pending.");
        }

        var previousStatus = proposal.PromotionStatus;
        var toolName = string.Empty;
        try
        {
            var metadata = ParseMetadata(proposal.MetadataJson);
            toolName = metadata.ToolName;
            // Proposal payloads are persisted before approval, but their target
            // write must still satisfy the canonical score contract before any
            // application/domain use case can persist a resource. Do not let
            // the generic apply-failure path turn a contract violation into a
            // misleading Failed lifecycle state.
            MemoryScoreContract.ValidateJsonPayload(metadata.PayloadJson);
            var appliedId = await ApplyAsync(metadata.ToolName, metadata.PayloadJson, cancellationToken);
            proposal.PromotionStatus = ConversationPromotionStatus.Promoted;
            proposal.PromotedMemoryId = appliedId;
            proposal.Error = string.Empty;
        }
        catch (MemoryScoreValidationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            proposal.PromotionStatus = ConversationPromotionStatus.Failed;
            proposal.Error = ex.Message;
            logger.LogWarning(
                ex,
                "ChatGPT proposal {ProposalId} approval failed while applying tool {ToolName} for project {ProjectId}.",
                proposal.Id,
                toolName,
                proposal.ProjectId);
        }

        proposal.GovernanceReason = proposal.PromotionStatus == ConversationPromotionStatus.Failed
            ? "Proposal approval failed while applying the proposed tool."
            : string.IsNullOrWhiteSpace(request.Note) ? "Approved." : request.Note.Trim();
        proposal.UpdatedAt = clock.UtcNow;
        await AddLifecycleAuditAsync(proposal, previousStatus, proposal.PromotionStatus, "Approve", cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResult(proposal);
    }

    public async Task<ChatGptProposalResult> RejectAsync(ChatGptProposalDecisionRequest request, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        var proposal = await LoadProposalForWriteAsync(request.ProposalId, actor, cancellationToken);
        ActorAuthorization.EnsureProjectAllowed(actor, proposal.ProjectId, write: true);
        if (IsMemoryEditProposal(proposal))
            return await RequireMemoryEditWorkflow().RejectAsync(request, cancellationToken);
        if (IsWorkItemProposal(proposal))
            return await (workItemWorkflow?.Invoke() ?? throw new WorkItemProposalOutcomeUnknownException())
                .RejectAsync(request, cancellationToken);
        if (proposal.PromotionStatus == ConversationPromotionStatus.Skipped)
        {
            return ToResult(proposal);
        }
        if (proposal.PromotionStatus != ConversationPromotionStatus.Pending)
        {
            throw new InvalidOperationException($"Proposal '{request.ProposalId}' is not pending.");
        }

        var previousStatus = proposal.PromotionStatus;
        proposal.PromotionStatus = ConversationPromotionStatus.Skipped;
        proposal.Error = string.IsNullOrWhiteSpace(request.Note) ? "Rejected." : request.Note.Trim();
        proposal.GovernanceReason = proposal.Error;
        proposal.UpdatedAt = clock.UtcNow;
        await AddLifecycleAuditAsync(proposal, previousStatus, proposal.PromotionStatus, "Reject", cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResult(proposal);
    }

    private async Task<Guid?> ApplyAsync(string toolName, string payloadJson, CancellationToken cancellationToken)
    {
        return toolName switch
        {
            "memory_upsert" => (await memoryService.UpsertAsync(Deserialize<MemoryUpsertRequest>(payloadJson), cancellationToken)).Id,
            "memory_update" => (await memoryService.UpdateAsync(Deserialize<MemoryUpdateRequest>(payloadJson), cancellationToken)).Id,
            "memory_archive" => (await memoryService.ArchiveAsync(Deserialize<MemoryArchiveRequest>(payloadJson), cancellationToken)).Id,
            "memory_move" => (await memoryService.MoveAsync(Deserialize<MemoryMoveRequest>(payloadJson), cancellationToken)).Id,
            "memory_delete" => (await memoryService.DeleteAsync(Deserialize<MemoryDeleteRequest>(payloadJson), cancellationToken)).Id,
            "project_cleanup_apply" => (await memoryService.ApplyProjectCleanupAsync(Deserialize<ProjectCleanupApplyRequest>(payloadJson), cancellationToken)).AppliedMemoryIds.FirstOrDefault(),
            "user_preference_upsert" => (await memoryService.UpsertUserPreferenceAsync(Deserialize<UserPreferenceUpsertRequest>(payloadJson), cancellationToken)).Id,
            "user_preference_archive" => (await memoryService.ArchiveUserPreferenceAsync(Deserialize<UserPreferenceArchiveRequest>(payloadJson), cancellationToken)).Id,
            "suggested_action_accept" => (await suggestedActionService.AcceptAsync(Deserialize<HubActionRequest>(payloadJson).Id, cancellationToken)).Action.Id,
            "suggested_action_dismiss" => (await suggestedActionService.DismissAsync(Deserialize<HubActionRequest>(payloadJson).Id, cancellationToken)).Id,
            "promote_log_slice_to_memory" => (await memoryService.PromoteLogSliceAsync(Deserialize<PromoteLogSliceRequest>(payloadJson), cancellationToken)).Id,
            "project_artifact_publish" => (await artifactExchangeService.PublishAsync(Deserialize<ProjectArtifactPublishRequest>(payloadJson), cancellationToken)).MemoryId,
            "managed_file_register" => await ApplyManagedFileProposalAsync(payloadJson, cancellationToken),
            "project_information_upsert" => (await projectInformationService.UpdateFromAgentAsync(Deserialize<ProjectInformationAgentUpdateRequest>(payloadJson), cancellationToken)).MemoryId,
            "project_information_update_lifecycle" => (await projectInformationService.UpdateLifecycleAsync(Deserialize<ProjectLifecycleUpdateRequest>(payloadJson), cancellationToken)).MemoryId,
            "project_hierarchy_set_children" => DeterministicProjectHierarchyResultId(
                await projectDiscussionService.SetChildrenAsync(Deserialize<ProjectHierarchySetChildrenRequest>(payloadJson), cancellationToken)),
            "discussion_thread_archive" => (await projectDiscussionService.SetThreadArchivedAsync(
                Deserialize<DiscussionThreadArchiveRequest>(payloadJson).ThreadId,
                Deserialize<DiscussionThreadArchiveRequest>(payloadJson).Archived,
                cancellationToken))?.Id,
            "project_work_item_archive" => throw new InvalidOperationException("Work item proposals require their durable dispatch workflow."),
            "enqueue_reindex" => (await memoryService.EnqueueReindexAsync(Deserialize<EnqueueReindexRequest>(payloadJson), cancellationToken)).JobId,
            _ => throw new InvalidOperationException($"Tool '{toolName}' is not supported for proposal approval.")
        };
    }

    private async Task<Guid> ApplyManagedFileProposalAsync(string payloadJson, CancellationToken cancellationToken)
    {
        var result = await managedFileService.CreateAsync(
            Deserialize<CreateManagedFileRequest>(payloadJson),
            cancellationToken);
        if (result.FileId is Guid fileId && result.Outcome is ManagedFileCreateOutcome.Created or ManagedFileCreateOutcome.ExactDuplicate)
            return fileId;
        throw new InvalidOperationException(
            $"Managed File registration requires an explicit caller decision before approval can complete (outcome: {result.Outcome}).");
    }

    private async Task<ConversationInsight> LoadProposalForWriteAsync(
        Guid id,
        ContextHubRequestActor actor,
        CancellationToken cancellationToken)
        => await ApplyActorScope(dbContext.ConversationInsights, actor)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new InvalidOperationException($"ChatGPT proposal '{id}' was not found.");

    /// <summary>
    /// Canonical proposal source/status/actor/ACL projection. Pending governance candidates
    /// must use this projection so terminal history remains auditable without becoming actionable.
    /// </summary>
    internal static IQueryable<ConversationInsight> ApplyActorScope(
        IQueryable<ConversationInsight> query,
        ContextHubRequestActor actor,
        IReadOnlyList<string>? projectIds = null,
        ChatGptProposalStatus? status = null)
    {
        // ConversationInsight has additional governance states, but they are not valid
        // proposal lifecycle states. Exclude them rather than mapping an unknown state to
        // Pending and accidentally creating an actionable zombie candidate.
        query = query
            .Where(x => x.SourceSystem == SourceSystem && x.Tags.Contains(ProposalTag))
            .Where(x => x.PromotionStatus == ConversationPromotionStatus.Pending ||
                        x.PromotionStatus == ConversationPromotionStatus.Promoted ||
                        x.PromotionStatus == ConversationPromotionStatus.Skipped ||
                        x.PromotionStatus == ConversationPromotionStatus.Failed);
        if (!actor.HasUser)
        {
            // A caller may invoke this helper outside the public methods; never return
            // legacy/unowned proposal rows to an unauthenticated or incomplete actor.
            return query.Where(_ => false);
        }

        query = query.Where(x => x.TenantId == actor.TenantId && x.OwnerUserId == actor.UserId);
        if (projectIds is not null)
        {
            var scopedProjects = projectIds.ToArray();
            query = query.Where(x => Memory.Application.ProjectContext.IdentityKeys(scopedProjects).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)));
        }
        else if (actor.AllowedProjectIds.Count > 0)
        {
            var allowedProjects = actor.AllowedProjectIds.ToArray();
            query = query.Where(x => Memory.Application.ProjectContext.IdentityKeys(allowedProjects).Contains(Memory.Application.ProjectContext.IdentityKey(x.ProjectId)) ||
                                     Memory.Application.ProjectContext.Matches(x.ProjectId, ProjectContext.SharedProjectId) ||
                                     Memory.Application.ProjectContext.Matches(x.ProjectId, ProjectContext.UserProjectId));
        }

        if (status.HasValue)
        {
            query = query.Where(x => x.PromotionStatus == ToPromotionStatus(status.Value));
        }

        return query;
    }

    internal static bool IsProposal(ConversationInsight insight)
        => insight.SourceSystem == SourceSystem && insight.Tags.Contains(ProposalTag);

    internal static IQueryable<ConversationInsight> ExcludeProposals(IQueryable<ConversationInsight> query)
        => query.Where(x => x.SourceSystem != SourceSystem || !x.Tags.Contains(ProposalTag));

    private async Task AddLifecycleAuditAsync(
        ConversationInsight proposal,
        ConversationPromotionStatus? previousStatus,
        ConversationPromotionStatus nextStatus,
        string action,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        proposal.GovernanceUpdatedAt = now;
        proposal.GovernanceLastReevaluatedAt = now;
        proposal.GovernanceLastEvidenceChangedAt = now;
        await dbContext.SecurityAuditEvents.AddAsync(new SecurityAuditEvent
        {
            TenantId = proposal.TenantId,
            ActorUserId = actorAccessor.Current.UserId,
            EventType = SecurityAuditEventType.ConversationInsightGovernanceUpdated,
            Outcome = nextStatus.ToString(),
            DetailsJson = JsonSerializer.Serialize(new
            {
                proposalId = proposal.Id,
                proposal.ProjectId,
                sourceSystem = SourceSystem,
                action = "ProposalLifecycleTransition",
                transition = action,
                fromStatus = previousStatus?.ToString(),
                toStatus = nextStatus.ToString(),
                governanceRunId = ParseMetadata(proposal.MetadataJson).GovernanceRunId
            }, JsonOptions),
            CreatedAt = now
        }, cancellationToken);
    }

    private IMemoryEditProposalWorkflow RequireMemoryEditWorkflow()
        => memoryEditWorkflow?.Invoke() ?? throw new InvalidOperationException("Memory edit proposal workflow is unavailable.");

    private static bool IsMemoryEditProposal(ConversationInsight proposal)
        => proposal.Tags.Contains(MemoryEditProposalContract.ToolTag, StringComparer.Ordinal)
            || string.Equals(proposal.SourceRef, $"{SourceSystem}:{MemoryEditProposalContract.ToolName}", StringComparison.Ordinal);

    private static bool IsWorkItemProposal(ConversationInsight proposal)
        => proposal.Tags.Contains("tool:" + WorkItemProposalContract.ToolName, StringComparer.Ordinal)
            || ParseMetadata(proposal.MetadataJson).ToolName == WorkItemProposalContract.ToolName;

    private static ChatGptProposalCreateRequest NormalizeWorkItemCreate(ChatGptProposalCreateRequest request, ContextHubRequestActor actor, string projectId)
    {
        if (request.ToolName.Trim() != WorkItemProposalContract.ToolName) return request;
        var archive = DeserializeStrict<ProjectWorkItemArchiveRequest>(request.PayloadJson);
        var run = NormalizeGovernanceRunId(request.GovernanceRunId);
        var original = WorkItemProposalContract.Command(projectId, archive with { RequestId = string.IsNullOrWhiteSpace(archive.RequestId) ? "creation-only" : archive.RequestId });
        var key = string.IsNullOrWhiteSpace(archive.RequestId)
            ? run.Length == 0 ? $"proposal:{Guid.NewGuid():N}"
                : "proposal:" + Hash(actor.TenantId?.ToString("D") ?? "", actor.UserId?.ToString("D") ?? "", run, WorkItemEditContract.Hash(original)).ToLowerInvariant()
            : archive.RequestId;
        var command = WorkItemProposalContract.Command(projectId, archive with { RequestId = key });
        var payload = archive with { ExpectedRevision = command.ExpectedRevision, RequestId = command.RequestId };
        return request with { PayloadJson = JsonSerializer.Serialize(payload, JsonOptions) };
    }

    private static void ValidateCreate(ChatGptProposalCreateRequest request)
    {
        if (!SupportedProposalTools.Contains(request.ToolName.Trim()))
        {
            throw new InvalidOperationException($"Tool '{request.ToolName}' is not supported for ChatGPT proposals.");
        }

        if (string.IsNullOrWhiteSpace(request.ProjectId))
        {
            throw new InvalidOperationException("ProjectId is required.");
        }

        ValidatePayload(request.ToolName.Trim(), request.PayloadJson);
    }

    private static void ValidatePayload(string toolName, string payloadJson)
    {
        _ = ParsePayload(payloadJson);
        MemoryScoreContract.ValidateJsonPayload(payloadJson);
        switch (toolName)
        {
            case "memory_upsert": _ = DeserializeStrict<MemoryUpsertRequest>(payloadJson); break;
            case "memory_update": EnsureId(DeserializeStrict<MemoryUpdateRequest>(payloadJson).Id, "Id"); break;
            case "memory_archive": EnsureId(DeserializeStrict<MemoryArchiveRequest>(payloadJson).Id, "Id"); break;
            case "memory_move": EnsureId(DeserializeStrict<MemoryMoveRequest>(payloadJson).Id, "Id"); break;
            case "memory_delete": EnsureId(DeserializeStrict<MemoryDeleteRequest>(payloadJson).Id, "Id"); break;
            case "project_cleanup_apply": _ = DeserializeStrict<ProjectCleanupApplyRequest>(payloadJson); break;
            case "user_preference_upsert": _ = DeserializeStrict<UserPreferenceUpsertRequest>(payloadJson); break;
            case "user_preference_archive": EnsureId(DeserializeStrict<UserPreferenceArchiveRequest>(payloadJson).Id, "Id"); break;
            case "suggested_action_accept": EnsureId(DeserializeStrict<HubActionRequest>(payloadJson).Id, "Id"); break;
            case "suggested_action_dismiss": EnsureId(DeserializeStrict<HubActionRequest>(payloadJson).Id, "Id"); break;
            case "promote_log_slice_to_memory": _ = DeserializeStrict<PromoteLogSliceRequest>(payloadJson); break;
            case "project_artifact_publish": _ = DeserializeStrict<ProjectArtifactPublishRequest>(payloadJson); break;
            case "managed_file_register": _ = DeserializeStrict<CreateManagedFileRequest>(payloadJson); break;
            case "project_information_upsert": _ = DeserializeStrict<ProjectInformationAgentUpdateRequest>(payloadJson); break;
            case "project_information_update_lifecycle": _ = DeserializeStrict<ProjectLifecycleUpdateRequest>(payloadJson); break;
            case "project_hierarchy_set_children": _ = DeserializeStrict<ProjectHierarchySetChildrenRequest>(payloadJson); break;
            case "discussion_thread_archive": EnsureId(DeserializeStrict<DiscussionThreadArchiveRequest>(payloadJson).ThreadId, "ThreadId"); break;
            case "project_work_item_archive": EnsureId(DeserializeStrict<ProjectWorkItemArchiveRequest>(payloadJson).WorkItemId, "WorkItemId"); break;
            case "enqueue_reindex":
                {
                    var request = DeserializeStrict<EnqueueReindexRequest>(payloadJson);
                    if (!request.MemoryItemId.HasValue && string.IsNullOrWhiteSpace(request.ProjectId))
                    {
                        throw new InvalidOperationException("Proposal payload for enqueue_reindex requires memoryItemId or projectId.");
                    }
                    if (request.MemoryItemId == Guid.Empty)
                    {
                        throw new InvalidOperationException("Proposal payload field 'memoryItemId' must be a non-empty UUID.");
                    }
                    break;
                }
            default: throw new InvalidOperationException($"Tool '{toolName}' is not supported for proposal validation.");
        }
    }

    private static void EnsureId(Guid id, string propertyName)
    {
        if (id == Guid.Empty) throw new InvalidOperationException($"Proposal payload field '{propertyName}' must be a non-empty UUID.");
    }

    private static Guid DeterministicProjectHierarchyResultId(ProjectHierarchyResult result)
    {
        var identity = $"{result.ParentProjectId}\n{string.Join('\n', result.ChildProjectIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}";
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
    }

    private static T DeserializeStrict<T>(string json)
    {
        try
        {
            var result = JsonSerializer.Deserialize<T>(json, StrictJsonOptions)
                         ?? throw new InvalidOperationException($"Payload could not be deserialized as {typeof(T).Name}.");
            ValidateRequiredConstructorArguments<T>(json);
            return result;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Payload does not match the {typeof(T).Name} schema: {ex.Message}", ex);
        }
    }

    private static void ValidateRequiredConstructorArguments<T>(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"Payload for {typeof(T).Name} must be a JSON object.");
        var constructor = typeof(T).GetConstructors()
            .OrderByDescending(x => x.GetParameters().Length)
            .FirstOrDefault();
        if (constructor is null) return;
        foreach (var parameter in constructor.GetParameters().Where(x => !x.HasDefaultValue))
        {
            var jsonName = JsonNamingPolicy.CamelCase.ConvertName(parameter.Name!);
            if (!TryGetProperty(document.RootElement, jsonName, out var value) || value.ValueKind == JsonValueKind.Null)
                throw new InvalidOperationException($"Proposal payload is missing required field '{jsonName}'.");
            if (parameter.ParameterType == typeof(string) && string.IsNullOrWhiteSpace(value.GetString()))
                throw new InvalidOperationException($"Proposal payload field '{jsonName}' must not be blank.");
            if (parameter.ParameterType == typeof(Guid) && (!value.TryGetGuid(out var id) || id == Guid.Empty))
                throw new InvalidOperationException($"Proposal payload field '{jsonName}' must be a non-empty UUID.");
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static T Deserialize<T>(string json)
        => JsonSerializer.Deserialize<T>(json, JsonOptions)
           ?? throw new InvalidOperationException($"Payload could not be deserialized as {typeof(T).Name}.");

    private static JsonElement ParsePayload(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            throw new InvalidOperationException("PayloadJson is required.");
        }

        using var document = JsonDocument.Parse(payloadJson);
        return document.RootElement.Clone();
    }

    private static ChatGptProposalMetadata ParseMetadata(string metadataJson) => ChatGptProposalProjection.ReadMetadata(metadataJson);
    private static ChatGptProposalResult ToResult(ConversationInsight item) => ChatGptProposalProjection.ToResult(item);

    private static ConversationPromotionStatus ToPromotionStatus(ChatGptProposalStatus status)
        => status switch
        {
            ChatGptProposalStatus.Pending => ConversationPromotionStatus.Pending,
            ChatGptProposalStatus.Applied => ConversationPromotionStatus.Promoted,
            ChatGptProposalStatus.Rejected => ConversationPromotionStatus.Skipped,
            ChatGptProposalStatus.Failed => ConversationPromotionStatus.Failed,
            _ => ConversationPromotionStatus.Pending
        };

    private static ChatGptProposalStatus ToProposalStatus(ConversationPromotionStatus status)
        => status switch
        {
            ConversationPromotionStatus.Pending => ChatGptProposalStatus.Pending,
            ConversationPromotionStatus.Promoted => ChatGptProposalStatus.Applied,
            ConversationPromotionStatus.Skipped => ChatGptProposalStatus.Rejected,
            ConversationPromotionStatus.Failed => ChatGptProposalStatus.Failed,
            _ => ChatGptProposalStatus.Pending
        };

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength].TrimEnd();

    private static string Hash(params string[] values)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", values))));

    private static string NormalizeGovernanceRunId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim();
        if (normalized.Length > 128)
        {
            throw new InvalidOperationException("GovernanceRunId must not exceed 128 characters.");
        }

        return normalized;
    }


}
