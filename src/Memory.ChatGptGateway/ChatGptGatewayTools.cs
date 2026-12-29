using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using Memory.Application;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Memory.ChatGptGateway;

[McpServerToolType]
public sealed class ChatGptGatewayTools(
    IContextHubBootstrapService bootstrapService,
    IMemoryService memoryService,
    IDashboardQueryService dashboardQueryService,
    ILogQueryService logQueryService,
    IConversationAutomationService conversationAutomationService,
    IConversationAdjudicationService conversationAdjudicationService,
    IProjectInformationService projectInformationService,
    IProjectDiscussionService projectDiscussionService,
    IAccessibleProjectService accessibleProjectService,
    IDailyMemoryReviewService dailyMemoryReviewService,
    IKnowledgeReviewService knowledgeReviewService,
    IGovernanceBatchExecutor governanceBatchExecutor,
    IAutonomousRetentionService autonomousRetentionService,
    IGovernanceRunReceiptService governanceRunReceipts,
    IGovernanceService governanceService,
    ISuggestedActionService suggestedActionService,
    IMemoryDataRetentionService retentionService,
    IProjectArtifactExchangeService artifactExchangeService,
    IManagedFileService managedFileService,
    IChatGptProposalService proposalService,
    IProjectWorkItemService projectWorkItemService,
    IAgentExecutionService agentExecutionService,
    ISkillService skillService,
    IRequestActorAccessor actorAccessor,
    IHttpContextAccessor httpContextAccessor,
    IMemoryManifestService manifestService,
    IWorkItemEditingService? workItemEditing = null,
    ILogger<ChatGptGatewayTools>? logger = null,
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

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true), Description("Preview evidence-bound conversation exception adjudication for one explicit ProjectId. Owner/Admin only; read-only, paginated, no proposal execution.")]
    public Task<ConversationAdjudicationPreviewResult> conversation_adjudication_preview(ConversationAdjudicationPreviewRequest request, CancellationToken cancellationToken = default)
        => conversationAdjudicationService.PreviewAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Manually adjudicate one conversation exception with its exact preview token and idempotent OperationId. Owner/Admin only; never approves proposals, mutates target resources, or overrides HostBlocked. Returns an append-only receipt.")]
    public Task<ConversationAdjudicationReceipt> conversation_insight_adjudicate(ConversationAdjudicationRequest request, CancellationToken cancellationToken = default)
        => conversationAdjudicationService.AdjudicateAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Describe ContextHub purpose, capabilities, startup flow, and projectId guidance.")]
    public ContextHubBootstrapResult describe_context_hub(string? projectId = null)
        => bootstrapService.Describe(new ContextHubBootstrapRequest(projectId));

    [McpServerTool(UseStructuredContent = true), Description("List remote ContextHub ProjectIds accessible to the current actor. The default ProjectId is never returned.")]
    public Task<IReadOnlyList<AccessibleProjectResult>> projects_list(int limit = 100, CancellationToken cancellationToken = default)
        => accessibleProjectService.ListAsync(limit, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Return the current authorized account's daily remote memory review. This single read-only tool performs server-side project scoping and does not change memories, preferences, proposals, or actions.")]
    public Task<DailyMemoryReviewResult> daily_memory_review(CancellationToken cancellationToken = default)
        => dailyMemoryReviewService.ReviewAsync(cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Run server-side full-coverage governance across every authorized active/archived Project and Shared durable memory, then return compact stable-snapshot candidate pages plus the other governance surfaces. Completion requires coverageComplete, no additional pages, and zero actionable items; governed exceptions return ConvergedWithExceptions.")]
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

    [McpServerTool(UseStructuredContent = true), Description("Idempotently classify a durable-memory governance finding as Deferred, RequiresUserDecision, or HostBlocked with an audited reason and governanceRunId. The finding remains in full coverage but is excluded from actionable convergence counts.")]
    public Task<GovernanceFindingResult> governance_finding_set_disposition(GovernanceFindingDispositionRequest request, CancellationToken cancellationToken = default)
        => governanceService.SetDispositionAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Reopen a durable-memory governance finding exception for explicit retry and increment its audited retry count.")]
    public Task<GovernanceFindingResult> governance_finding_reopen(GovernanceFindingReopenRequest request, CancellationToken cancellationToken = default)
        => governanceService.ReopenAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List persisted global user preferences for remote knowledge-governance review.")]
    public Task<IReadOnlyList<UserPreferenceResult>> user_preferences_list(UserPreferenceListRequest request, CancellationToken cancellationToken = default)
        => memoryService.ListUserPreferencesAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List staged conversation insights for the current actor's authorized projects.")]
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

    [McpServerTool(UseStructuredContent = true), Description("List pending or historical governance suggested actions for one explicitly authorized ProjectId.")]
    public Task<IReadOnlyList<SuggestedActionResult>> suggested_actions_list(SuggestedActionListRequest request, CancellationToken cancellationToken = default)
        => suggestedActionService.ListAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Classify remote memory-retention candidates for the current actor's accessible ProjectIds. This is read-only and never deletes or archives memory.")]
    public async Task<MemoryDataRetentionRunResult> memory_retention_preview(CancellationToken cancellationToken = default)
    {
        var projects = await accessibleProjectService.ListAsync(200, cancellationToken);
        var projectIds = projects.Where(project => project.CanRead).Select(project => project.ProjectId).ToArray();
        if (projectIds.Length == 0)
        {
            throw new InvalidOperationException("No readable ProjectId is available for retention preview.");
        }

        var tenantId = actorAccessor.Current.TenantId
            ?? throw new InvalidOperationException("Retention preview requires an authenticated tenant actor.");

        return await retentionService.RunAsync(
            new MemoryDataRetentionRunRequest(
                TriggeredBy: "chatgpt-mcp-gateway:retention-preview",
                Mode: MemoryDataRetentionRunMode.Classify,
                PreviewOnly: false,
                ProjectIds: projectIds,
                TenantId: tenantId),
            "chatgpt-mcp-gateway:retention-preview",
            cancellationToken);
    }

    [McpServerTool(UseStructuredContent = true), Description("Preview safe project cleanup candidates for one explicitly authorized ProjectId. This is read-only and never deletes or archives memory.")]
    public Task<ProjectCleanupPreviewResult> project_cleanup_preview(ProjectCleanupPreviewRequest request, CancellationToken cancellationToken = default)
        => memoryService.PreviewProjectCleanupAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Build a structured ContextHub working context for the current task.")]
    public Task<WorkingContextResult> build_working_context(WorkingContextRequest request, CancellationToken cancellationToken = default)
        => memoryService.BuildWorkingContextAsync(
            request with
            {
                Telemetry = new RetrievalTelemetryContext("build_working_context", "chatgpt-mcp-gateway", "ChatGPT task context bootstrap")
            },
            cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Search ContextHub memory items using hybrid keyword and semantic retrieval.")]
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
                new RetrievalTelemetryContext("memory_search", "chatgpt-mcp-gateway", "ChatGPT memory search"),
                canonicalTag),
            cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Get a single ContextHub memory item by id.")]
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

    [McpServerTool(UseStructuredContent = true), Description("Read durable project information before starting work in a ProjectId.")]
    public Task<ProjectInformationResult?> project_information_get(string projectId, CancellationToken cancellationToken = default)
        => projectInformationService.GetAsync(projectId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List cross-project discussion threads visible to an authorized participant ProjectId.")]
    public Task<IReadOnlyList<DiscussionThreadResult>> discussion_threads_list(DiscussionThreadListRequest request, CancellationToken cancellationToken = default)
        => projectDiscussionService.ListThreadsAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Read the latest bounded discussion page without marking read. Use beforeMessageId with the first returned ID for older history, afterMessageId with the last ID for updates, or messageId alone for one receipt. Pages are chronological. Check hasOlder and hasNewer. Limit 1-50.")]
    public Task<DiscussionThreadDetailResult?> discussion_thread_get(Guid threadId, string readerProjectId,
        CancellationToken cancellationToken = default, int limit = 40, Guid? beforeMessageId = null, Guid? afterMessageId = null, Guid? messageId = null)
        => projectDiscussionService.GetPageAsync(threadId, readerProjectId, new(limit, beforeMessageId, afterMessageId, messageId), cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Close a cross-project discussion when the authorized actor has write access to its HostProjectId. Closed discussions retain their history and reject new replies.")]
    public Task<DiscussionThreadResult?> discussion_thread_close(Guid threadId, CancellationToken cancellationToken = default)
        => projectDiscussionService.CloseThreadAsync(threadId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Archive a cross-project discussion. Archived threads are hidden from default lists and reject mutations until restored.")]
    public Task<DiscussionThreadResult?> discussion_thread_archive(Guid threadId, CancellationToken cancellationToken = default)
        => projectDiscussionService.SetThreadArchivedAsync(threadId, archived: true, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Restore an archived cross-project discussion without changing its Open or Closed status.")]
    public Task<DiscussionThreadResult?> discussion_thread_restore(Guid threadId, CancellationToken cancellationToken = default)
        => projectDiscussionService.SetThreadArchivedAsync(threadId, archived: false, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a persistent cross-project discussion. The host and every participant must be authorized to the OAuth actor.")]
    public Task<DiscussionThreadDetailResult> discussion_thread_create(DiscussionThreadCreateRequest request, CancellationToken cancellationToken = default)
        => projectDiscussionService.CreateThreadAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Post a message to an open cross-project discussion as an authorized participant ProjectId.")]
    public Task<DiscussionMessageResult> discussion_message_create(DiscussionMessageCreateRequest request, CancellationToken cancellationToken = default)
        => projectDiscussionService.AddMessageAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Read configured child ProjectIds for an authorized parent ProjectId.")]
    public Task<ProjectHierarchyResult> project_hierarchy_get_children(string parentProjectId, CancellationToken cancellationToken = default)
        => projectDiscussionService.GetChildrenAsync(parentProjectId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Set child ProjectIds for an authorized parent ProjectId. This changes project-management hierarchy metadata only, not memory sharing.")]
    public Task<ProjectHierarchyResult> project_hierarchy_set_children(ProjectHierarchySetChildrenRequest request, CancellationToken cancellationToken = default)
        => projectDiscussionService.SetChildrenAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List user-managed project work items for one explicitly authorized ProjectId.")]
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

    [McpServerTool(UseStructuredContent = true), Description("Create a user-managed project work item for one explicitly authorized ProjectId.")]
    public Task<ProjectWorkItemResult> project_work_item_create(ProjectWorkItemCreateRequest request, CancellationToken cancellationToken = default)
        => projectWorkItemService.CreateAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Edit one work item using its original read Revision and RequestId. Use Operation/Edit for stable checklist edits or explicit Reopen; Edit.DueAt Mode=Clear clears a due date. Unknown outcome requires exact receipt/hash recovery before retry, never latest-fill or a new request identity.")]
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

    [McpServerTool(UseStructuredContent = true), Description("Propose an update to the durable project description. DisplayName is UI-managed and cannot be changed by ChatGPT or MCP agents.")]
    public Task<ChatGptProposalResult> project_information_upsert(ProjectInformationAgentUpdateRequest request, string? governanceRunId = null, CancellationToken cancellationToken = default)
        => CreateProposalAsync("project_information_upsert", request.ProjectId, request.ProjectId, "Update project information.", request, governanceRunId, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Propose hiding, unhiding, archiving, or restoring a project. Archiving excludes its memories from default search and build_working_context after approval.")]
    public Task<ChatGptProposalResult> project_information_update_lifecycle(ProjectLifecycleUpdateRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("project_information_update_lifecycle", request.ProjectId, request.Action.ToString(), "Update project lifecycle.", request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List project-scoped artifact exchange records shared by agents using the same ProjectId.")]
    public Task<IReadOnlyList<ProjectArtifactResult>> project_artifacts_list(ProjectArtifactListRequest request, CancellationToken cancellationToken = default)
        => artifactExchangeService.ListAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Search project-scoped summaries, snippets, and logical ContextHub managed-file references shared by agents using the same ProjectId.")]
    public Task<IReadOnlyList<ProjectArtifactResult>> project_artifacts_search(ProjectArtifactSearchRequest request, CancellationToken cancellationToken = default)
        => artifactExchangeService.SearchAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Get one project-scoped artifact exchange record by memory id.")]
    public Task<ProjectArtifactResult?> project_artifact_get(Guid memoryId, CancellationToken cancellationToken = default)
        => artifactExchangeService.GetAsync(memoryId, cancellationToken);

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

    [McpServerTool(UseStructuredContent = true), Description("Search runtime logs by text, service, level, or identifiers.")]
    public Task<IReadOnlyList<LogEntryResult>> log_search(LogQueryRequest request, CancellationToken cancellationToken = default)
        => logQueryService.SearchAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Read raw runtime logs using filters such as service name, trace id, and time window.")]
    public Task<IReadOnlyList<LogEntryResult>> log_read(LogQueryRequest request, CancellationToken cancellationToken = default)
        => logQueryService.SearchAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Ingest a ChatGPT conversation checkpoint into ContextHub staging for later promotion.")]
    public Task<ConversationIngestResult> conversation_ingest(ConversationIngestRequest request, CancellationToken cancellationToken = default)
        => conversationAutomationService.IngestAsync(
            request with
            {
                SourceSystem = string.IsNullOrWhiteSpace(request.SourceSystem)
                    ? ChatGptProposalService.SourceSystem
                    : request.SourceSystem
            },
            cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to upsert a durable ContextHub memory item. Approval is required before the memory is changed.")]
    public Task<ChatGptProposalResult> memory_upsert(MemoryUpsertRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("memory_upsert", request.ProjectId, request.Title, request.Summary, request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to update a durable ContextHub memory item. Approval is required before the memory is changed.")]
    public Task<ChatGptProposalResult> memory_update(MemoryUpdateRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("memory_update", request.ProjectId ?? ProjectContext.DefaultProjectId, "Update memory item", $"Update memory item {request.Id:D}.", request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false),
        Description("Create a versioned memory edit proposal using the explicit ProjectId, MemoryId, original ExpectedVersion and stable RequestId. A separate approval applies the edit. Reuse the original intent to recover its proposal.")]
    public Task<ChatGptProposalResult> memory_edit(MemoryEditCommand request, CancellationToken cancellationToken = default)
        => ProposalBoundaryAsync(() => CreateProposalAsync(MemoryEditProposalContract.ToolName, request.ProjectId,
            "Edit memory item", $"Edit memory item {request.MemoryId:D}.", request, cancellationToken), cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false),
        Description("Read a committed direct memory edit receipt using the original ProjectId, MemoryId, RequestId, intent hash and hash version. Requires current access. Recover proposal edits using the original proposal.")]
    public async Task<MemoryEditReceipt?> memory_edit_receipt_get(MemoryEditRecoveryRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            return await (memoryEditing ?? throw new InvalidOperationException("Memory editing is unavailable."))
                .ReadReceiptAsync(request, cancellationToken);
        }
        catch (SafeEditConflictException error)
        { throw new McpException(JsonSerializer.Serialize(new { code = error.Code })); }
        catch (Exception error) when (error is UnauthorizedAccessException or KeyNotFoundException)
        { throw new McpException("{\"code\":\"EditUnavailable\"}"); }
        catch (ArgumentException) { throw new McpException("{\"code\":\"InvalidEditIntent\"}"); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            logger?.LogWarning("The original memory edit receipt could not be read.");
            throw new McpException("{\"code\":\"RequestOutcomeUnknown\"}");
        }
    }

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to archive or restore a durable ContextHub memory item. Approval is required before the memory is changed.")]
    public Task<ChatGptProposalResult> memory_archive(MemoryArchiveRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("memory_archive", request.ProjectId ?? ProjectContext.DefaultProjectId, "Archive memory item", $"Change archive state for memory item {request.Id:D}.", request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to move a durable ContextHub memory item to another ProjectId. Approval is required before the memory is changed.")]
    public Task<ChatGptProposalResult> memory_move(MemoryMoveRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("memory_move", request.SourceProjectId ?? request.TargetProjectId, "Move memory item", $"Move memory item {request.Id:D} to {request.TargetProjectId}.", request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to permanently delete one durable ContextHub memory item. Approval is required before the memory is changed.")]
    public Task<ChatGptProposalResult> memory_delete(MemoryDeleteRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("memory_delete", request.ProjectId ?? ProjectContext.DefaultProjectId, "Delete memory item", $"Delete memory item {request.Id:D}.", request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to archive or delete selected safe cleanup candidates in one ProjectId. Approval is required before memory is changed.")]
    public Task<ChatGptProposalResult> project_cleanup_apply(ProjectCleanupApplyRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("project_cleanup_apply", request.ProjectId, "Apply project cleanup", $"Apply {request.Action} cleanup to {request.MemoryIds?.Count ?? 0} memory item(s) in {request.ProjectId}.", request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to create or update a durable ContextHub user preference. Approval is required before the preference is changed.")]
    public Task<ChatGptProposalResult> user_preference_upsert(UserPreferenceUpsertRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("user_preference_upsert", ProjectContext.UserProjectId, request.Title, request.Rationale, request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to archive or restore a global user preference. Approval is required before it is changed.")]
    public Task<ChatGptProposalResult> user_preference_archive(UserPreferenceArchiveRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("user_preference_archive", ProjectContext.UserProjectId, "Archive user preference", $"Change archive state for preference {request.Id:D}.", request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to accept a governance suggested action. Approval is required before it is executed.")]
    public Task<ChatGptProposalResult> suggested_action_accept(HubActionRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("suggested_action_accept", ProjectContext.SharedProjectId, "Accept suggested action", $"Accept suggested action {request.Id:D}.", request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to dismiss a governance suggested action. Approval is required before it is changed.")]
    public Task<ChatGptProposalResult> suggested_action_dismiss(HubActionRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("suggested_action_dismiss", ProjectContext.SharedProjectId, "Dismiss suggested action", $"Dismiss suggested action {request.Id:D}.", request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to promote a selected log slice into durable memory. Approval is required before memory is changed.")]
    public Task<ChatGptProposalResult> promote_log_slice_to_memory(PromoteLogSliceRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("promote_log_slice_to_memory", request.ProjectId, request.Title, $"Promote logs matching '{request.Query ?? request.TraceId ?? request.ServiceName ?? "selected filters"}'.", request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to publish a project summary, snippet, or logical ContextHub managed-file reference. Approval is required before shared project knowledge is changed.")]
    public Task<ChatGptProposalResult> project_artifact_publish(ProjectArtifactPublishRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("project_artifact_publish", request.ProjectId, request.Title, request.Summary, request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create a pending proposal to register a completed ContextHub-managed upload as a logical managed file. Provider locators are never accepted.")]
    public Task<ChatGptProposalResult> managed_file_register(CreateManagedFileRequest request, CancellationToken cancellationToken = default)
        => CreateProposalAsync("managed_file_register", request.ProjectId ?? ProjectContext.DefaultProjectId, request.FileName, request.Purpose, request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("List pending, applied, rejected, or failed ChatGPT write proposals for review.")]
    public Task<IReadOnlyList<ChatGptProposalResult>> chatgpt_proposals_list(ChatGptProposalListRequest request, CancellationToken cancellationToken = default)
        => proposalService.ListAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Create an idempotent proposal for a scheduled governance run. Reusing the same GovernanceRunId, tool, project, and payload returns the original proposal.")]
    public async Task<ChatGptProposalResult> chatgpt_governance_proposal_create(ChatGptGovernanceProposalRequest request, CancellationToken cancellationToken = default)
    {
        var user = ResolveOAuthUser();
        return await ProposalBoundaryAsync(() => proposalService.CreateAsync(new(request.ToolName, request.ProjectId,
            request.PayloadJson, request.Title, request.Summary, user.Subject, user.Email, user.Name, request.GovernanceRunId), cancellationToken), cancellationToken);
    }

    [McpServerTool(UseStructuredContent = true), Description("Approve a ChatGPT write proposal and apply it through ContextHub write use cases.")]
    public Task<ChatGptProposalResult> chatgpt_proposal_approve(ChatGptProposalDecisionRequest request, CancellationToken cancellationToken = default)
        => ProposalBoundaryAsync(() => proposalService.ApproveAsync(request, cancellationToken), cancellationToken);

    [McpServerTool(UseStructuredContent = true), Description("Reject a pending ChatGPT write proposal without changing durable ContextHub memory.")]
    public Task<ChatGptProposalResult> chatgpt_proposal_reject(ChatGptProposalDecisionRequest request, CancellationToken cancellationToken = default)
        => ProposalBoundaryAsync(() => proposalService.RejectAsync(request, cancellationToken), cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Search legal, relevant Skill candidates for execution startup or a bounded evidence-driven re-search. The agent may select zero, one, or multiple results.")]
    public Task<SkillSearchForExecutionResult> skills_search_for_execution(SkillSearchForExecutionRequest request, CancellationToken cancellationToken = default)
        => skillService.SearchForExecutionAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Record a structured Skill rejection or release reason with bounded redacted evidence and determine whether another search round is allowed.")]
    public Task<SkillResolutionFeedbackResult> skills_resolution_feedback(SkillResolutionFeedbackRequest request, CancellationToken cancellationToken = default)
        => skillService.RecordFeedbackAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Select exact candidate SkillVersions and pin their content hashes after dependency and conflict validation.")]
    public Task<SkillSelectForExecutionResult> skills_select_for_execution(SkillSelectForExecutionRequest request, CancellationToken cancellationToken = default)
        => skillService.SelectAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Read an exact content-hash-pinned portable SkillVersion. Revoked or unpinned versions fail closed.")]
    public Task<SkillVersionBundleResult> skill_version_get(SkillVersionGetRequest request, CancellationToken cancellationToken = default)
        => skillService.GetPinnedVersionAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Materialize an exact pinned SkillVersion into an execution-isolated read-only workspace.")]
    public Task<SkillMaterializationResult> skill_version_materialize(SkillMaterializeRequest request, CancellationToken cancellationToken = default)
        => skillService.MaterializeAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false), Description("Clean only execution-scoped Skill materializations; immutable registry content and telemetry remain intact.")]
    public Task<SkillMaterializationCleanupResult> skills_materialization_cleanup(SkillMaterializationCleanupRequest request, CancellationToken cancellationToken = default)
        => skillService.CleanupMaterializationsAsync(request, cancellationToken);

    [McpServerTool(UseStructuredContent = true, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Record append-only redacted Skill invocation start, success, or failure evidence for an exact pin.")]
    public Task<SkillTelemetryRecordResult> skills_invocation_record(SkillInvocationRecordRequest request, CancellationToken cancellationToken = default)
        => skillService.RecordInvocationAsync(request, cancellationToken);

    private Task<ChatGptProposalResult> CreateProposalAsync<T>(
        string toolName,
        string projectId,
        string title,
        string summary,
        T payload,
        CancellationToken cancellationToken)
        => CreateProposalAsync(toolName, projectId, title, summary, payload, null, cancellationToken);

    private async Task<ChatGptProposalResult> CreateProposalAsync<T>(
        string toolName,
        string projectId,
        string title,
        string summary,
        T payload,
        string? governanceRunId,
        CancellationToken cancellationToken)
    {
        var user = ResolveOAuthUser();
        try
        {
            return await proposalService.CreateAsync(
                new ChatGptProposalCreateRequest(
                    toolName,
                    projectId,
                    JsonSerializer.Serialize(payload, JsonOptions),
                    title,
                    summary,
                    user.Subject,
                    user.Email,
                    user.Name,
                    governanceRunId),
                cancellationToken);
        }
        catch (MemoryScoreValidationException ex)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private OAuthUser ResolveOAuthUser()
    {
        var user = httpContextAccessor.HttpContext?.User;
        if (user is null)
        {
            return new OAuthUser(string.Empty, string.Empty, string.Empty);
        }

        return new OAuthUser(
            ReadClaim(user, GatewayAuthentication.SubjectClaim, ClaimTypes.NameIdentifier, "sub"),
            ReadClaim(user, ClaimTypes.Email, "email"),
            ReadClaim(user, ClaimTypes.Name, "name"));
    }

    private static string ReadClaim(ClaimsPrincipal principal, params string[] types)
    {
        foreach (var type in types)
        {
            var value = principal.FindFirstValue(type);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private sealed record OAuthUser(string Subject, string Email, string Name);

    private async Task<ChatGptProposalResult> ProposalBoundaryAsync(Func<Task<ChatGptProposalResult>> action, CancellationToken cancellationToken)
    {
        try { return await action(); }
        catch (McpException) { throw; }
        catch (MemoryScoreValidationException error) { throw new McpException(error.Message, error); }
        catch (SafeEditConflictException error)
        { throw new McpException(JsonSerializer.Serialize(new { code = error.Code, currentRevision = error.CurrentRevision, detail = error.Message })); }
        catch (UnauthorizedAccessException) { throw new McpException("Proposal operation is unavailable."); }
        catch (KeyNotFoundException) { throw new McpException("Proposal operation is unavailable."); }
        catch (ArgumentException) { throw new McpException("Invalid proposal intent. Retain the original proposal and read version."); }
        catch (InvalidOperationException) { throw new McpException("Invalid proposal state. Reload without replacing its original intent."); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            logger?.LogWarning("Proposal outcome requires original receipt recovery.");
            throw new McpException("{\"code\":\"ProposalOutcomeUnknown\",\"detail\":\"Recover the original proposal receipt; do not create another request.\"}");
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
}
