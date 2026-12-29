using System.ComponentModel;
using Memory.Application;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System.Text.Json;

namespace Memory.McpServer;

[McpServerToolType]
public sealed class MemoryMcpTools(
    IContextHubBootstrapService bootstrapService,
    IMemoryService memoryService,
    IDashboardQueryService dashboardQueryService,
    ILogQueryService logQueryService,
    IConversationAutomationService conversationAutomationService,
    IConversationAdjudicationService conversationAdjudicationService,
    IProjectDiscussionService projectDiscussionService,
    IProjectWorkItemService projectWorkItemService,
    IAgentExecutionService agentExecutionService,
    ISkillService skillService,
    IKnowledgeReviewService knowledgeReviewService,
    IGovernanceBatchExecutor governanceBatchExecutor,
    IAutonomousRetentionService autonomousRetentionService,
    IGovernanceRunReceiptService governanceRunReceipts,
    IGovernanceService governanceService,
    IProjectInformationService projectInformationService,
    IProjectArtifactExchangeService artifactExchangeService,
    IManagedFileService managedFileService,
    IChatGptProposalService chatGptProposalService,
    IMaintenanceCoordinator maintenanceCoordinator,
    IMemoryManifestService manifestService,
    IWorkItemEditingService? workItemEditing = null,
    ILogger<MemoryMcpTools>? logger = null,
    IMemoryEditingService? memoryEditing = null)
{
    [McpServerTool(UseStructuredContent = true), Description("Freeze or resume a bounded metadata-only immutable memory ID/version manifest. Reuse requestId after timeout; no content read or governance execution. Historical snapshots without a manifest cannot be reconstructed.")]
    public async Task<MemoryManifestPage> memory_manifest_read(MemoryManifestReadRequest request, CancellationToken cancellationToken = default)
    {
        try { return await manifestService.ReadAsync(request, cancellationToken); }
        catch (MemoryManifestException ex) { throw new McpException(ex.Code, ex); }
    }

    [McpServerTool(UseStructuredContent = true), Description("Compare up to 100 frozen manifest members with current metadata. Returns Unchanged, Changed, or RemovedOrMoved; never fetches memory content. Body readers must independently compare the returned body version.")]
    public async Task<IReadOnlyList<MemoryManifestVerification>> memory_manifest_verify(MemoryManifestVerifyRequest request, CancellationToken cancellationToken = default)
    {
        try { return await manifestService.VerifyAsync(request, cancellationToken); }
        catch (MemoryManifestException ex) { throw new McpException(ex.Code, ex); }
    }

    [McpServerTool(UseStructuredContent = true, ReadOnly = true), Description("Preview evidence-bound conversation exception adjudication for one explicit ProjectId. Owner/Admin only; read-only, paginated, no proposal execution.")]
    public Task<ConversationAdjudicationPreviewResult> conversation_adjudication_preview(ConversationAdjudicationPreviewRequest request, CancellationToken cancellationToken = default)
        => conversationAdjudicationService.PreviewAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Manually adjudicate one conversation exception with its exact preview token and idempotent OperationId. Owner/Admin only; never approves proposals, mutates target resources, or overrides HostBlocked. Returns an append-only receipt.")]
    public Task<ConversationAdjudicationReceipt> conversation_insight_adjudicate(ConversationAdjudicationRequest request, CancellationToken cancellationToken = default)
        => conversationAdjudicationService.AdjudicateAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Describe ContextHub purpose, capabilities, startup flow, and projectId guidance for first-time agent onboarding.")]
    public ContextHubBootstrapResult describe_context_hub(string? projectId = null)
        => bootstrapService.Describe(new ContextHubBootstrapRequest(projectId));

    [McpServerTool(UseStructuredContent = true), Description("Search memory items using hybrid keyword and semantic retrieval.")]
    public Task<IReadOnlyList<MemorySearchHit>> memory_search(
        string query,
        int limit = 10,
        bool includeArchived = false,
        string projectId = ProjectContext.DefaultProjectId,
        IReadOnlyList<string>? includedProjectIds = null,
        MemoryQueryMode queryMode = MemoryQueryMode.CurrentOnly,
        bool useSummaryLayer = false,
        [Description("Optional exact canonical tag name or alias for current knowledge items.")] string? canonicalTag = null,
        CancellationToken cancellationToken = default)
        => memoryService.SearchAsync(
            new MemorySearchRequest(
                query,
                limit,
                includeArchived,
                projectId,
                includedProjectIds,
                queryMode,
                useSummaryLayer,
                new RetrievalTelemetryContext("memory_search", "mcp", "ad hoc retrieval"),
                canonicalTag),
            cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Get a single memory item by id.")]
    public Task<MemoryDocument?> memory_get(Guid id, CancellationToken cancellationToken = default)
        => memoryService.GetAsync(id, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false),
        Description("Read a bounded page of historical memory revision summaries. Requires explicit ProjectId and MemoryId; access uses the current memory scope. The summary does not contain the historical body.")]
    public Task<PagedResult<MemoryRevisionResult>?> memory_revisions_list(
        string projectId, Guid memoryId, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default)
        => dashboardQueryService.GetMemoryRevisionsAsync(projectId, memoryId, page, pageSize, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false),
        Description("Read one historical memory revision body by explicit ProjectId, MemoryId and RevisionId. Missing, mismatched and inaccessible items all return unavailable.")]
    public Task<MemoryRevisionBodyResult?> memory_revision_get(
        string projectId, Guid memoryId, Guid revisionId, CancellationToken cancellationToken = default)
        => dashboardQueryService.GetMemoryRevisionAsync(projectId, memoryId, revisionId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Read the durable project information that agents must use as fixed background before task-specific memory retrieval.")]
    public Task<ProjectInformationResult?> project_information_get(string projectId, CancellationToken cancellationToken = default)
        => projectInformationService.GetAsync(projectId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create or update the durable name and description for one ProjectId. This information is included in build_working_context.")]
    public Task<ProjectInformationResult> project_information_upsert(ProjectInformationAgentUpdateRequest request, CancellationToken cancellationToken = default)
        => projectInformationService.UpdateFromAgentAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Hide, unhide, archive, or restore a project. Archived projects are excluded from default memory search and build_working_context. Safe deletion is only eligible seven days after archival and is not performed by this tool.")]
    public Task<ProjectInformationResult> project_information_update_lifecycle(ProjectLifecycleUpdateRequest request, CancellationToken cancellationToken = default)
        => projectInformationService.UpdateLifecycleAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Publish a project-scoped summary, snippet, or logical ContextHub managed-file reference for other agents using the same ProjectId.")]
    public Task<ProjectArtifactResult> project_artifact_publish(ProjectArtifactPublishRequest request, CancellationToken cancellationToken = default)
        => artifactExchangeService.PublishAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Register a completed ContextHub-managed upload as a logical managed file. The request accepts only ContextHub object and file identities, never provider locators.")]
    public Task<ManagedFileCreateResult> managed_file_register(CreateManagedFileRequest request, CancellationToken cancellationToken = default)
        => managedFileService.CreateAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List authorized logical managed files for one ProjectId without exposing storage-provider details.")]
    public Task<IReadOnlyList<ManagedFileInventoryResult>> managed_files_list(string projectId, int limit = 50, CancellationToken cancellationToken = default)
        => string.IsNullOrWhiteSpace(projectId)
            ? throw new McpException("projectId is required.")
            : managedFileService.ListAsync(projectId, limit, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Search authorized logical managed files for one ProjectId and return provider-neutral file/version identities and safe snippets.")]
    public Task<IReadOnlyList<ManagedFileSearchResult>> managed_files_search(string projectId, string query, int limit = 20, CancellationToken cancellationToken = default)
        => string.IsNullOrWhiteSpace(projectId)
            ? throw new McpException("projectId is required.")
            : managedFileService.SearchAsync(projectId, query, limit, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List project-scoped artifact exchange records for the same ProjectId.")]
    public Task<IReadOnlyList<ProjectArtifactResult>> project_artifacts_list(ProjectArtifactListRequest request, CancellationToken cancellationToken = default)
        => artifactExchangeService.ListAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Search project-scoped artifact exchange records by content, title, summary, or source reference.")]
    public Task<IReadOnlyList<ProjectArtifactResult>> project_artifacts_search(ProjectArtifactSearchRequest request, CancellationToken cancellationToken = default)
        => artifactExchangeService.SearchAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Get one project-scoped artifact exchange record by memory id.")]
    public Task<ProjectArtifactResult?> project_artifact_get(Guid memoryId, CancellationToken cancellationToken = default)
        => artifactExchangeService.GetAsync(memoryId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create or replace a memory item using an external key.")]
    public Task<MemoryDocument> memory_upsert(MemoryUpsertToolRequest request, CancellationToken cancellationToken = default)
    {
        var applicationRequest = request.ToApplicationRequest();
        ValidateScoresForMcp(() => MemoryScoreContract.Validate(applicationRequest));
        return memoryService.UpsertAsync(applicationRequest, cancellationToken);
    }

    [McpServerTool(UseStructuredContent = true), Description("Update an existing memory item by id.")]
    public Task<MemoryDocument> memory_update(MemoryUpdateToolRequest request, CancellationToken cancellationToken = default)
    {
        var applicationRequest = request.ToApplicationRequest();
        ValidateScoresForMcp(() => MemoryScoreContract.Validate(applicationRequest));
        return memoryService.UpdateAsync(applicationRequest, cancellationToken);
    }

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false),
        Description("Apply a versioned edit using the explicit ProjectId, MemoryId, original ExpectedVersion and stable RequestId. Replay the original intent to recover its committed receipt.")]
    public Task<MemoryEditReceipt> memory_edit(MemoryEditCommand request, CancellationToken cancellationToken = default)
        => MemoryEditBoundaryAsync(() => RequireMemoryEditing().ApplyAsync(request, cancellationToken), cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false),
        Description("Read a committed direct memory edit receipt using the original ProjectId, MemoryId, RequestId, intent hash and hash version. Requires current access to the memory.")]
    public Task<MemoryEditReceipt?> memory_edit_receipt_get(MemoryEditRecoveryRequest request, CancellationToken cancellationToken = default)
        => MemoryEditBoundaryAsync(() => RequireMemoryEditing().ReadReceiptAsync(request, cancellationToken), cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Archive or restore an existing memory item by id.")]
    public Task<MemoryDocument> memory_archive(MemoryArchiveRequest request, CancellationToken cancellationToken = default)
        => memoryService.ArchiveAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Restore an archived memory item by id.")]
    public Task<MemoryDocument> memory_restore(Guid id, string? projectId = null, string? reason = null, CancellationToken cancellationToken = default)
        => memoryService.ArchiveAsync(new MemoryArchiveRequest(id, projectId, Archived: false, reason), cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Move a memory item to another ProjectId after validating access and duplicate external keys.")]
    public Task<MemoryDocument> memory_move(MemoryMoveRequest request, CancellationToken cancellationToken = default)
        => memoryService.MoveAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Permanently delete one memory item by id. Use project_cleanup_preview first for bulk cleanup.")]
    public Task<MemoryDeleteResult> memory_delete(MemoryDeleteRequest request, CancellationToken cancellationToken = default)
        => memoryService.DeleteAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Preview safe cleanup candidates for one ProjectId, such as migrated tombstones, removed markers, archived items, or low-value remnants.")]
    public Task<ProjectCleanupPreviewResult> project_cleanup_preview(ProjectCleanupPreviewRequest request, CancellationToken cancellationToken = default)
        => memoryService.PreviewProjectCleanupAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Archive or delete selected safe cleanup candidates in one ProjectId. Unsafe active memories are skipped.")]
    public Task<ProjectCleanupApplyResult> project_cleanup_apply(ProjectCleanupApplyRequest request, CancellationToken cancellationToken = default)
        => memoryService.ApplyProjectCleanupAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Build a structured working context for the current task.")]
    public Task<WorkingContextResult> build_working_context(WorkingContextRequest request, CancellationToken cancellationToken = default)
        => memoryService.BuildWorkingContextAsync(
            request with
            {
                Telemetry = new RetrievalTelemetryContext("build_working_context", "mcp", "task context bootstrap")
            },
            cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Read current ContextHub maintenance state, including scheduled/draining/running phase and active leases.")]
    public Task<MaintenanceStatusResult> maintenance_status(CancellationToken cancellationToken = default)
        => maintenanceCoordinator.GetStatusAsync(cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Heartbeat an agent lease so maintenance can wait for active work to finish before entering running maintenance.")]
    public Task<MaintenanceLeaseHeartbeatResult> maintenance_lease_heartbeat(MaintenanceLeaseHeartbeatRequest request, CancellationToken cancellationToken = default)
        => maintenanceCoordinator.HeartbeatLeaseAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Complete an agent lease after work finishes so scheduled maintenance can proceed.")]
    public Task<MaintenanceStatusResult> maintenance_lease_complete(MaintenanceLeaseCompleteRequest request, CancellationToken cancellationToken = default)
        => maintenanceCoordinator.CompleteLeaseAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Ingest a completed conversation turn or checkpoint into the conversation staging layer for automatic promotion.")]
    public Task<ConversationIngestResult> conversation_ingest(ConversationIngestRequest request, CancellationToken cancellationToken = default)
        => conversationAutomationService.IngestAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List staged conversation sessions for audit or debugging.")]
    public Task<IReadOnlyList<ConversationSessionResult>> conversation_sessions_list(ConversationSessionListRequest request, CancellationToken cancellationToken = default)
        => conversationAutomationService.ListSessionsAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List staged conversation insights and their promotion state.")]
    public Task<IReadOnlyList<ConversationInsightResult>> conversation_insights_list(ConversationInsightListRequest request, CancellationToken cancellationToken = default)
        => conversationAutomationService.ListInsightsAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Read one conversation insight and its current governance/promotion status.")]
    public Task<ConversationInsightResult?> conversation_insight_status(Guid insightId, CancellationToken cancellationToken = default)
        => conversationAutomationService.GetInsightAsync(insightId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Idempotently return a failed conversation insight to Pending and enqueue promotion if no equivalent job is already pending.")]
    public Task<ConversationInsightResult> conversation_insight_retry(ConversationInsightGovernanceRequest request, CancellationToken cancellationToken = default)
        => conversationAutomationService.RetryInsightAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Idempotently skip a pending or failed conversation insight with a governance reason.")]
    public Task<ConversationInsightResult> conversation_insight_skip(ConversationInsightGovernanceRequest request, CancellationToken cancellationToken = default)
        => conversationAutomationService.SkipInsightAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Idempotently mark an actionable conversation insight as Deferred, RequiresUserDecision, or HostBlocked with an audited reason. Exception states are excluded from automatic retry and may be manually retried later.")]
    public Task<ConversationInsightResult> conversation_insight_set_disposition(ConversationInsightDispositionRequest request, CancellationToken cancellationToken = default)
        => conversationAutomationService.SetInsightDispositionAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Set the child repositories managed by a parent ProjectId. This controls project structure only; it does not copy memories or grant token access.")]
    public Task<ProjectHierarchyResult> project_hierarchy_set_children(ProjectHierarchySetChildrenRequest request, CancellationToken cancellationToken = default)
        => projectDiscussionService.SetChildrenAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List the explicitly configured child repositories for a parent ProjectId.")]
    public Task<ProjectHierarchyResult> project_hierarchy_get_children(string parentProjectId, CancellationToken cancellationToken = default)
        => projectDiscussionService.GetChildrenAsync(parentProjectId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a persistent cross-project discussion hosted by HostProjectId. Only the listed participant projects can read or reply; discussion messages never become memories or knowledge.")]
    public Task<DiscussionThreadDetailResult> discussion_thread_create(DiscussionThreadCreateRequest request, CancellationToken cancellationToken = default)
        => projectDiscussionService.CreateThreadAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List cross-project discussion threads visible to one participant ProjectId, optionally filtered by host project or status. Archived threads are excluded unless IncludeArchived is true.")]
    public Task<IReadOnlyList<DiscussionThreadResult>> discussion_threads_list(DiscussionThreadListRequest request, CancellationToken cancellationToken = default)
        => projectDiscussionService.ListThreadsAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Read the latest bounded discussion page without marking read. Use beforeMessageId with the first returned ID for older history, afterMessageId with the last ID for updates, or messageId alone for one receipt. Pages are chronological. Check hasOlder and hasNewer. Limit 1-50.")]
    public Task<DiscussionThreadDetailResult?> discussion_thread_get(Guid threadId, string readerProjectId,
        CancellationToken cancellationToken = default, int limit = 40, Guid? beforeMessageId = null, Guid? afterMessageId = null, Guid? messageId = null)
        => projectDiscussionService.GetPageAsync(threadId, readerProjectId, new(limit, beforeMessageId, afterMessageId, messageId), cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Close a cross-project discussion. Only an actor with write access to the thread HostProjectId can close it; closed threads retain their history and reject new replies.")]
    public Task<DiscussionThreadResult?> discussion_thread_close(Guid threadId, CancellationToken cancellationToken = default)
        => projectDiscussionService.CloseThreadAsync(threadId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Archive a cross-project discussion. Archived threads are hidden from default lists and reject mutations until restored.")]
    public Task<DiscussionThreadResult?> discussion_thread_archive(Guid threadId, CancellationToken cancellationToken = default)
        => projectDiscussionService.SetThreadArchivedAsync(threadId, archived: true, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Restore an archived cross-project discussion without changing its Open or Closed status.")]
    public Task<DiscussionThreadResult?> discussion_thread_restore(Guid threadId, CancellationToken cancellationToken = default)
        => projectDiscussionService.SetThreadArchivedAsync(threadId, archived: false, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Reply to a cross-project discussion as SenderProjectId. The sender must be a participant and writable for the current actor.")]
    public Task<DiscussionMessageResult> discussion_message_create(DiscussionMessageCreateRequest request, CancellationToken cancellationToken = default)
        => projectDiscussionService.AddMessageAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a project work item. Work items are distinct from automated governance suggested actions.")]
    public Task<ProjectWorkItemResult> project_work_item_create(ProjectWorkItemCreateRequest request, CancellationToken cancellationToken = default)
        => projectWorkItemService.CreateAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Edit one work item using its original read Revision and RequestId. For structural checklist edits or explicit Reopen, use Operation and Edit. Use Edit.DueAt Mode=Clear to clear a due date. If outcome is unknown, recover the exact request receipt/hash before retrying; never fill latest or invent another request identity.")]
    public Task<ProjectWorkItemResult> project_work_item_update(ProjectWorkItemUpdateRequest request, CancellationToken cancellationToken = default)
        => WorkItemBoundaryAsync(() => projectWorkItemService.UpdateAsync(request, cancellationToken));

    [McpServerTool(UseStructuredContent = true), Description("Explicitly and auditably exclude or restore one governance acceptance tracker for one existing governanceRunId. Only tenant owners or administrators may change this project-scoped relationship; ordinary work items remain actionable.")]
    public Task<ProjectWorkItemResult> project_work_item_set_governance_exclusion(ProjectWorkItemGovernanceExclusionRequest request, CancellationToken cancellationToken = default)
        => WorkItemBoundaryAsync(() => projectWorkItemService.SetGovernanceExclusionAsync(request, cancellationToken));

    [McpServerTool(UseStructuredContent = true), Description("Set one checklist completion using ExpectedRevision and RequestId. Explicitly Reopen a Completed work item through project_work_item_update before unchecking. Unknown outcome requires exact receipt recovery.")]
    public Task<ProjectWorkItemResult> project_work_item_checklist_update(Guid workItemId, Guid checklistItemId, bool isCompleted,
        CancellationToken cancellationToken = default, long? expectedRevision = null, string? requestId = null)
        => WorkItemBoundaryAsync(() => projectWorkItemService.SetChecklistItemCompletionAsync(new ProjectWorkItemChecklistUpdateRequest(
            workItemId, checklistItemId, isCompleted, expectedRevision, requestId), cancellationToken));

    [McpServerTool(UseStructuredContent = true), Description("Archive a project work item. Archived work items are hidden from default lists and reject mutations until restored.")]
    public Task<ProjectWorkItemResult> project_work_item_archive(Guid workItemId, CancellationToken cancellationToken = default,
        long? expectedRevision = null, string? requestId = null)
        => WorkItemBoundaryAsync(() => projectWorkItemService.SetArchivedAsync(new ProjectWorkItemArchiveRequest(workItemId, true, expectedRevision, requestId), cancellationToken));

    [McpServerTool(UseStructuredContent = true), Description("Restore an archived project work item without changing its business status.")]
    public Task<ProjectWorkItemResult> project_work_item_restore(Guid workItemId, CancellationToken cancellationToken = default,
        long? expectedRevision = null, string? requestId = null)
        => WorkItemBoundaryAsync(() => projectWorkItemService.SetArchivedAsync(new ProjectWorkItemArchiveRequest(workItemId, false, expectedRevision, requestId), cancellationToken));

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false),
        Description("Read one committed work-item edit receipt for the same actor/project/target/request and original intent hash/version. This is the original result, not current state. Null means no committed receipt was observed, not proof the edit never arrived. This read never replays a mutation.")]
    public Task<WorkItemEditReceipt?> project_work_item_edit_receipt_get(WorkItemEditRecoveryRequest request, CancellationToken cancellationToken = default)
        => WorkItemBoundaryAsync(() => (workItemEditing ?? throw new NotSupportedException("Work item receipt recovery is unavailable."))
            .ReadReceiptAsync(request, cancellationToken));

    [McpServerTool(UseStructuredContent = true), Description("List project work items. Archived work items are excluded unless IncludeArchived is true. These are user-managed project tasks, not governance suggested actions.")]
    public Task<IReadOnlyList<ProjectWorkItemResult>> project_work_items_list(ProjectWorkItemListRequest request, CancellationToken cancellationToken = default)
        => projectWorkItemService.ListAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false),
        Description("Read the current work item and its original-read Revision by explicit ProjectId and WorkItemId. Archived items require IncludeArchived. Missing or inaccessible items return the same unavailable result.")]
    public Task<ProjectWorkItemResult?> project_work_item_get(string projectId, Guid workItemId, bool includeArchived = false, CancellationToken cancellationToken = default)
        => projectWorkItemService.GetInProjectAsync(projectId, workItemId, includeArchived, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Create one immutable, versioned execution package for an active project work item. This management operation never completes or cancels the business work item.")]
    public Task<AgentExecutionResult> agent_execution_prepare(AgentExecutionPrepareRequest request, CancellationToken cancellationToken = default)
        => agentExecutionService.PrepareAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Atomically claim the highest-priority eligible execution compatible with the repository, agent type, project ACL, and capabilities. Returns NoEligibleWork when none is legal.")]
    public Task<AgentExecutionClaimResult> agent_execution_claim_next(AgentExecutionClaimRequest request, CancellationToken cancellationToken = default)
        => agentExecutionService.ClaimNextAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Read one agent execution package and current lease-safe lifecycle state.")]
    public Task<AgentExecutionResult?> agent_execution_get(Guid executionId, CancellationToken cancellationToken = default)
        => agentExecutionService.GetAsync(executionId, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Renew an owned execution lease using its exact token and fencing version. Revalidates pinned Skills and fails closed on revocation or policy drift.")]
    public Task<AgentExecutionMutationResult> agent_execution_heartbeat(AgentExecutionLeaseRequest request, CancellationToken cancellationToken = default)
        => agentExecutionService.HeartbeatAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Append a structured execution checkpoint and evidence while renewing the owned lease and revalidating pinned Skills.")]
    public Task<AgentExecutionMutationResult> agent_execution_checkpoint(AgentExecutionCheckpointRequest request, CancellationToken cancellationToken = default)
        => agentExecutionService.CheckpointAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Stop an execution as blocked with a structured reason and evidence. This does not change the business work item status.")]
    public Task<AgentExecutionMutationResult> agent_execution_block(AgentExecutionTerminalRequest request, CancellationToken cancellationToken = default)
        => agentExecutionService.BlockAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Record successful execution completion with evidence. This does not automatically complete the business work item.")]
    public Task<AgentExecutionMutationResult> agent_execution_complete(AgentExecutionTerminalRequest request, CancellationToken cancellationToken = default)
        => agentExecutionService.CompleteAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Record a retryable or terminal execution failure with structured reason and evidence.")]
    public Task<AgentExecutionMutationResult> agent_execution_fail(AgentExecutionTerminalRequest request, CancellationToken cancellationToken = default)
        => agentExecutionService.FailAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Relinquish an owned execution lease with structured evidence without mutating the business work item.")]
    public Task<AgentExecutionMutationResult> agent_execution_abandon(AgentExecutionTerminalRequest request, CancellationToken cancellationToken = default)
        => agentExecutionService.AbandonAsync(request, cancellationToken);

    /// <summary>Expose the existing manager cancellation use case without changing work item lifecycle.</summary>
    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Management-only cancellation of an execution with preserved history and audit. Requires Admin or AgentExecutionsManage and project write authority; does not change the business work item.")]
    public Task<AgentExecutionMutationResult> agent_execution_cancel(AgentExecutionCancelRequest request, CancellationToken cancellationToken = default)
        => agentExecutionService.CancelAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Return a bounded Top-N set of legal SkillVersion candidates for one execution after ACL, lifecycle, binding, capability, risk, version, and policy hard filters. The agent remains responsible for final applicability judgment.")]
    public Task<SkillSearchForExecutionResult> skills_search_for_execution(SkillSearchForExecutionRequest request, CancellationToken cancellationToken = default)
        => skillService.SearchForExecutionAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Record structured candidate rejection or selected-skill release evidence. Feedback is idempotent and may authorize only a bounded next search round; it never forces use of an inapplicable skill.")]
    public Task<SkillResolutionFeedbackResult> skills_resolution_feedback(SkillResolutionFeedbackRequest request, CancellationToken cancellationToken = default)
        => skillService.RecordFeedbackAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Pin zero-trust exact immutable SkillVersions selected from one resolution, including required dependency closure and conflict validation.")]
    public Task<SkillSelectForExecutionResult> skills_select_for_execution(SkillSelectForExecutionRequest request, CancellationToken cancellationToken = default)
        => skillService.SelectAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Return the portable bundle for an exact contentHash-pinned SkillVersion. Revoked or unpinned versions fail closed.")]
    public Task<SkillVersionBundleResult> skill_version_get(SkillVersionGetRequest request, CancellationToken cancellationToken = default)
        => skillService.GetPinnedVersionAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Materialize an accepted exact SkillVersion into an execution-isolated read-only workspace backed by a content-addressed cache.")]
    public Task<SkillMaterializationResult> skill_version_materialize(SkillMaterializeRequest request, CancellationToken cancellationToken = default)
        => skillService.MaterializeAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false), Description("Clean execution-scoped Skill materializations after completion, failure, or workspace cleanup without removing immutable registry content or audit evidence.")]
    public Task<SkillMaterializationCleanupResult> skills_materialization_cleanup(SkillMaterializationCleanupRequest request, CancellationToken cancellationToken = default)
        => skillService.CleanupMaterializationsAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Record redacted, append-only, idempotent Skill invocation start or terminal evidence for an exact pinned contentHash.")]
    public Task<SkillTelemetryRecordResult> skills_invocation_record(SkillInvocationRecordRequest request, CancellationToken cancellationToken = default)
        => skillService.RecordInvocationAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Run server-side full-coverage governance across every authorized active/archived Project and Shared durable memory, then return compact stable-snapshot candidate pages plus user preferences, discussions, work items, insights, actions, and proposals.")]
    public Task<KnowledgeReviewResult> knowledge_review(KnowledgeReviewRequest request, CancellationToken cancellationToken = default)
        => knowledgeReviewService.ReviewAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description(GovernanceToolContract.ExecuteDescription)]
    public async Task<GovernanceBatchExecuteResult> governance_batch_execute(GovernanceBatchExecuteRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            return await governanceBatchExecutor.ExecuteAsync(request, cancellationToken);
        }
        catch (GovernanceBatchException ex)
        {
            return GovernanceBatchExecuteResult.Failure(request, ex);
        }
    }

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Read the canonical governance tool contract version, schema hash, published catalog version, and supported actions.")]
    public GovernanceToolContractResult governance_contract_get()
        => GovernanceToolContract.Describe();

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Read the latest immutable governance run receipt and outcome-recovery state for the current actor and GovernanceRunId. A null result means the run was not received for this actor.")]
    public Task<GovernanceRunReceiptResult?> governance_run_get(string governanceRunId, CancellationToken cancellationToken = default)
        => governanceRunReceipts.GetAsync(governanceRunId, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("List a bounded page of latest immutable governance run receipts with outcome-recovery state for the current actor, optionally filtered by ProjectId.")]
    public Task<IReadOnlyList<GovernanceRunReceiptResult>> governance_runs_list(GovernanceRunReceiptListRequest request, CancellationToken cancellationToken = default)
        => governanceRunReceipts.ListAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Read the immutable minimal tombstone for a hard-deleted resource without returning original content, chunks, vectors, revisions, or payloads.")]
    public Task<ResourceTombstoneResult?> governance_tombstone_get(Guid resourceId, string? projectId = null, CancellationToken cancellationToken = default)
        => autonomousRetentionService.GetTombstoneAsync(resourceId, projectId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Idempotently classify a durable-memory governance finding as Deferred, RequiresUserDecision, or HostBlocked with an audited reason and governanceRunId.")]
    public Task<GovernanceFindingResult> governance_finding_set_disposition(GovernanceFindingDispositionRequest request, CancellationToken cancellationToken = default)
        => governanceService.SetDispositionAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Reopen a durable-memory governance finding exception for explicit retry and increment its audited retry count.")]
    public Task<GovernanceFindingResult> governance_finding_reopen(GovernanceFindingReopenRequest request, CancellationToken cancellationToken = default)
        => governanceService.ReopenAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Enqueue a background reindex job for the current or target embedding model.")]
    public Task<EnqueueReindexResult> enqueue_reindex(EnqueueReindexRequest request, CancellationToken cancellationToken = default)
        => memoryService.EnqueueReindexAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Enqueue a background job to rebuild the read-only shared summary layer for a project and its referenced projects, or all projects when projectId is omitted.")]
    public Task<EnqueueSummaryRefreshResult> enqueue_summary_refresh(EnqueueSummaryRefreshRequest request, CancellationToken cancellationToken = default)
        => memoryService.EnqueueSummaryRefreshAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Read raw runtime logs using filters such as service name, trace id, and time window.")]
    public Task<IReadOnlyList<LogEntryResult>> log_read(LogQueryRequest request, CancellationToken cancellationToken = default)
        => logQueryService.SearchAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Search runtime logs by text, service, level, or identifiers.")]
    public Task<IReadOnlyList<LogEntryResult>> log_search(LogQueryRequest request, CancellationToken cancellationToken = default)
        => logQueryService.SearchAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Promote a selected log slice into a durable memory item for later retrieval.")]
    public Task<MemoryDocument> promote_log_slice_to_memory(PromoteLogSliceRequest request, CancellationToken cancellationToken = default)
        => memoryService.PromoteLogSliceAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create or update an explicit user preference that should be reused across sessions and repositories.")]
    public Task<UserPreferenceResult> user_preference_upsert(UserPreferenceUpsertToolRequest request, CancellationToken cancellationToken = default)
    {
        var applicationRequest = request.ToApplicationRequest();
        ValidateScoresForMcp(() => MemoryScoreContract.Validate(applicationRequest));
        return memoryService.UpsertUserPreferenceAsync(applicationRequest, cancellationToken);
    }

    [McpServerTool(UseStructuredContent = true), Description("List persisted user preferences that guide coding style, tooling choices, and constraints.")]
    public Task<IReadOnlyList<UserPreferenceResult>> user_preference_list(UserPreferenceListRequest request, CancellationToken cancellationToken = default)
        => memoryService.ListUserPreferencesAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Archive or restore a user preference by id.")]
    public Task<UserPreferenceResult> user_preference_archive(UserPreferenceArchiveRequest request, CancellationToken cancellationToken = default)
        => memoryService.ArchiveUserPreferenceAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List pending, applied, rejected, or failed ChatGPT write proposals for review.")]
    public Task<IReadOnlyList<ChatGptProposalResult>> chatgpt_proposals_list(ChatGptProposalListRequest request, CancellationToken cancellationToken = default)
        => chatGptProposalService.ListAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Approve a ChatGPT write proposal and apply it through ContextHub write use cases.")]
    public Task<ChatGptProposalResult> chatgpt_proposal_approve(ChatGptProposalDecisionRequest request, CancellationToken cancellationToken = default)
        => chatGptProposalService.ApproveAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Reject a pending ChatGPT write proposal without changing durable ContextHub memory.")]
    public Task<ChatGptProposalResult> chatgpt_proposal_reject(ChatGptProposalDecisionRequest request, CancellationToken cancellationToken = default)
        => chatGptProposalService.RejectAsync(request, cancellationToken);

    private static void ValidateScoresForMcp(Action validation)
    {
        try
        {
            validation();
        }
        catch (MemoryScoreValidationException ex)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private async Task<T> WorkItemBoundaryAsync<T>(Func<Task<T>> operation)
    {
        try { return await operation(); }
        catch (SafeEditConflictException error)
        {
            throw new McpException(JsonSerializer.Serialize(new { code = error.Code, currentRevision = error.CurrentRevision, detail = error.Message }));
        }
        catch (UnauthorizedAccessException) { throw new McpException("Work item operation is unavailable."); }
        catch (KeyNotFoundException) { throw new McpException("Work item operation is unavailable."); }
        catch (ArgumentException) { throw new McpException("Invalid edit intent; verify the original read revision and explicit fields."); }
        catch (InvalidOperationException) { throw new McpException("Invalid edit state; reload and compare while retaining the draft."); }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            logger?.LogError(error, "Work item operation outcome could not be confirmed.");
            throw new McpException("RequestOutcomeUnknown: recover the original request identity and intent hash; do not automatically replay or create a new request.");
        }
    }

    private IMemoryEditingService RequireMemoryEditing()
        => memoryEditing ?? throw new InvalidOperationException("Memory editing is unavailable.");

    private async Task<T> MemoryEditBoundaryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        try { return await operation(); }
        catch (SafeEditConflictException error)
        {
            var currentVersion = error.Code == SafeEditConflictCodes.StaleReadVersion ? error.CurrentRevision : null;
            throw new McpException(JsonSerializer.Serialize(new { code = error.Code, currentVersion }));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or KeyNotFoundException)
        { throw new McpException("{\"code\":\"EditUnavailable\"}"); }
        catch (Exception error) when (error is ArgumentException or MemoryScoreValidationException)
        { throw new McpException("{\"code\":\"InvalidEditIntent\"}"); }
        catch (MaintenanceUnavailableException) { throw new McpException("{\"code\":\"MaintenanceUnavailable\"}"); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            logger?.LogWarning("The original memory edit outcome could not be confirmed.");
            throw new McpException("{\"code\":\"RequestOutcomeUnknown\"}");
        }
    }
}
