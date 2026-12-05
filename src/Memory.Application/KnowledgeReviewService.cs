using Memory.Domain;

namespace Memory.Application;

public sealed class KnowledgeReviewService(
    IGovernanceProjectScopeResolver governanceScope,
    IMemoryDataRetentionService retentionService,
    IConversationAutomationService conversationService,
    ISuggestedActionService suggestedActions,
    IMemoryService memoryService,
    IChatGptProposalService proposals,
    IProjectDiscussionService discussions,
    IProjectWorkItemService workItems,
    IDurableMemoryGovernanceService durableGovernance,
    IFullGovernancePlanService fullGovernance,
    IRequestActorAccessor actorAccessor,
    IGovernanceRunReceiptService runReceipts,
    IClock clock) : IKnowledgeReviewService
{
    private const int PageSize = 200;
    internal const decimal MinimumInsightImportance = .70m;
    internal const decimal MinimumInsightConfidence = .75m;

    public async Task<KnowledgeReviewResult> ReviewAsync(KnowledgeReviewRequest request, CancellationToken cancellationToken)
    {
        var startedAt = clock.UtcNow;
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        var projects = await ResolveReviewProjectsAsync(request.ProjectIds, cancellationToken);

        var tenantId = actor.TenantId ?? throw new InvalidOperationException("Knowledge review requires an authenticated tenant actor.");
        var limit = Math.Clamp(request.LimitPerSection, 1, 200);
        var offset = Math.Max(0, request.Offset);
        var governanceRunId = NormalizeGovernanceRunId(request.GovernanceRunId);
        var ids = projects.Select(x => x.ProjectId).ToArray();
        var retention = await retentionService.RunAsync(new MemoryDataRetentionRunRequest(
            TriggeredBy: $"knowledge-review:{governanceRunId}",
            Mode: MemoryDataRetentionRunMode.Classify,
            PreviewOnly: false,
            PreviewLimit: limit,
            PreviewOffset: offset,
            ProjectIds: ids,
            TenantId: tenantId,
            IncludeCandidateDetails: true), $"knowledge-review:{governanceRunId}", cancellationToken);

        var insightResults = new List<ConversationInsightResult>();
        var actionResults = new List<SuggestedActionResult>();
        var proposalResults = new List<ChatGptProposalResult>();
        var discussionResults = new Dictionary<Guid, DiscussionThreadResult>();
        var workItemResults = new List<ProjectWorkItemResult>();
        // Materialize semantic findings before reading execution queues so findings produced by
        // this review are executable in the same Review -> Execute cycle.
        var governanceSnapshot = await durableGovernance.GetOrCreateSnapshotAsync(ids, governanceRunId, request.IsReReview, cancellationToken,
            persistResourceChanges: !request.ReadOnlyPlan);
        var fullGovernancePlan = await fullGovernance.BuildAsync(ids, governanceRunId, governanceSnapshot, cancellationToken,
            persistResourceChanges: !request.ReadOnlyPlan);
        foreach (var project in projects.Where(x => !ProjectContext.IsUser(x.ProjectId)))
        {
            var projectId = project.ProjectId;
            var isShared = ProjectContext.IsShared(projectId);
            if (isShared && !project.CanRead)
            {
                continue;
            }

            var reviewFilter = isShared ? KnowledgeReviewInsightFilter.ExceptionsOnly : KnowledgeReviewInsightFilter.HighSignalAndExceptions;
            var projectInsights = await LoadAllAsync((pageOffset, pageLimit) => conversationService.ListInsightsAsync(
                new ConversationInsightListRequest(projectId, Limit: pageLimit, Offset: pageOffset)
                {
                    ReviewFilter = reviewFilter
                }, cancellationToken));
            if (isShared)
            {
                // Shared contributes only persisted exceptions in this review's readable scope.
                insightResults.AddRange(projectInsights.Where(IsStoredInsightException));
                continue;
            }

            insightResults.AddRange(projectInsights);
            foreach (var thread in await LoadAllAsync((pageOffset, pageLimit) => discussions.ListThreadsAsync(
                         new DiscussionThreadListRequest(ProjectId: projectId, Status: "Open", Limit: Math.Min(pageLimit, 100), Offset: pageOffset), cancellationToken), 100))
            {
                discussionResults[thread.Id] = thread;
            }
            workItemResults.AddRange(await LoadAllAsync((pageOffset, pageLimit) => workItems.ListAsync(
                new ProjectWorkItemListRequest(projectId, Limit: pageLimit, Offset: pageOffset), cancellationToken)));
        }

        foreach (var projectId in ids.Append(ProjectContext.SharedProjectId).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            actionResults.AddRange(await LoadAllAsync((pageOffset, pageLimit) => suggestedActions.ListAsync(
                new SuggestedActionListRequest(projectId, SuggestedActionStatus.Pending, Limit: pageLimit, Offset: pageOffset), cancellationToken)));
            proposalResults.AddRange(await LoadAllAsync((pageOffset, pageLimit) => proposals.ListAsync(
                new ChatGptProposalListRequest(projectId, ChatGptProposalStatus.Pending, pageLimit, pageOffset), cancellationToken)));
        }

        var preferences = await LoadAllAsync((pageOffset, pageLimit) => memoryService.ListUserPreferencesAsync(
            new UserPreferenceListRequest(IncludeArchived: false, Limit: pageLimit, Offset: pageOffset), cancellationToken));
        var sharedRetention = await retentionService.RunAsync(new MemoryDataRetentionRunRequest(
            TriggeredBy: $"knowledge-review-shared:{governanceRunId}",
            Mode: MemoryDataRetentionRunMode.Classify,
            PreviewOnly: false,
            PreviewLimit: limit,
            PreviewOffset: offset,
            ProjectIds: [ProjectContext.SharedProjectId],
            TenantId: tenantId,
            IncludeCandidateDetails: true), $"knowledge-review-shared:{governanceRunId}", cancellationToken);
        var sharedCandidates = sharedRetention.AutoDeleteCandidates.Concat(sharedRetention.ReviewCandidates)
            .OrderBy(x => x.UpdatedAtUtc)
            .ThenBy(x => x.MemoryId)
            .ToArray();
        var orderedDiscussions = discussionResults.Values.OrderByDescending(x => x.UpdatedAt).ToArray();
        var orderedWorkItems = workItemResults.OrderBy(x => x.Status == ProjectWorkItemStatus.Completed || x.Status == ProjectWorkItemStatus.Cancelled)
            .ThenByDescending(x => x.Priority).ThenBy(x => x.DueAt).ThenByDescending(x => x.UpdatedAt).ToArray();
        var orderedInsights = insightResults
            .Where(x => x.PromotionStatus == ConversationPromotionStatus.Pending)
            .Where(x => x.Importance >= MinimumInsightImportance && x.Confidence >= MinimumInsightConfidence)
            .OrderByDescending(x => x.UpdatedAt)
            .ToArray();
        var orderedActions = actionResults.OrderByDescending(x => x.UpdatedAt).ToArray();
        var orderedProposals = proposalResults.OrderByDescending(x => x.UpdatedAt).ToArray();

        var sharedPage = sharedCandidates;
        var preferencePage = Page(preferences, offset, limit);
        var discussionPage = Page(orderedDiscussions, offset, limit);
        var workItemPage = Page(orderedWorkItems, offset, limit);
        var insightPage = Page(orderedInsights, offset, limit);
        var actionPage = Page(orderedActions, offset, limit);
        var proposalPage = Page(orderedProposals, offset, limit);
        var projectGovernancePage = Page(governanceSnapshot.ProjectCandidates, offset, limit);
        var sharedGovernancePage = Page(governanceSnapshot.SharedCandidates, offset, limit);
        var projectGovernancePageInfo = PageInfo(projectGovernancePage, governanceSnapshot.ProjectCandidates.Count, offset, limit) with
        {
            Continuation = BuildContinuation(governanceSnapshot.Coverage.SnapshotToken, "project", offset, projectGovernancePage.Length, governanceSnapshot.ProjectCandidates.Count)
        };
        var sharedGovernancePageInfo = PageInfo(sharedGovernancePage, governanceSnapshot.SharedCandidates.Count, offset, limit) with
        {
            Continuation = BuildContinuation(governanceSnapshot.Coverage.SnapshotToken, "shared", offset, sharedGovernancePage.Length, governanceSnapshot.SharedCandidates.Count)
        };
        var pagination = new KnowledgeReviewPaginationResult(
            projectGovernancePageInfo,
            sharedGovernancePageInfo,
            PageInfo(preferencePage, preferences.Count, offset, limit),
            PageInfo(discussionPage, orderedDiscussions.Length, offset, limit),
            PageInfo(workItemPage, orderedWorkItems.Length, offset, limit),
            PageInfo(insightPage, orderedInsights.Length, offset, limit),
            PageInfo(actionPage, orderedActions.Length, offset, limit),
            PageInfo(proposalPage, orderedProposals.Length, offset, limit));

        static bool IsWorkItemActionable(ProjectWorkItemResult workItem) =>
            workItem.Status is ProjectWorkItemStatus.Pending or ProjectWorkItemStatus.InProgress or ProjectWorkItemStatus.Blocked;
        var excludedGovernanceTrackers = orderedWorkItems
            .Where(IsWorkItemActionable)
            .Where(x => x.GovernanceExclusions.Any(exclusion =>
                exclusion.IsActive && string.Equals(exclusion.GovernanceRunId, governanceRunId, StringComparison.Ordinal)))
            .ToArray();
        var workItemGovernanceActionCount = orderedWorkItems.Count(x =>
            IsWorkItemActionable(x) && !excludedGovernanceTrackers.Any(excluded => excluded.Id == x.Id));
        var actionableCount = fullGovernancePlan.GovernanceActionableCount;
        var deferredCount = insightResults.Count(x => x.PromotionStatus == ConversationPromotionStatus.Deferred) + governanceSnapshot.DeferredCount;
        var userDecisionCount = insightResults.Count(x => x.PromotionStatus == ConversationPromotionStatus.RequiresUserDecision) +
                                governanceSnapshot.RequiresUserDecisionCount + fullGovernancePlan.GovernedExceptionCount;
        var hostBlockedCount = insightResults.Count(x => x.PromotionStatus == ConversationPromotionStatus.HostBlocked) + governanceSnapshot.HostBlockedCount;
        var coverageComplete = fullGovernancePlan.Coverage.CoverageComplete && !fullGovernancePlan.Coverage.HasMore;
        var convergence = BuildConvergence(
            request.IsReReview,
            coverageComplete,
            pagination.HasMore,
            actionableCount,
            deferredCount,
            userDecisionCount,
            hostBlockedCount,
            workItemGovernanceActionCount,
            excludedGovernanceTrackers.Length);

        var candidateCount = CountCandidates(fullGovernancePlan.Coverage);
        // The completed review receipt retains this evidence fingerprint. The first
        // scheduled batch builds its plan later and must match the reviewed proof.
        var bindDeferredEvidence = request.ReceiptContractIdentity == ScheduledGovernanceDeferredInsightReview.Identity;
        var deferredInsightEvidence = fullGovernancePlan.Items
            .Where(item => item.ItemKind == GovernanceItemKind.ConversationInsight && item.AuthorityResourceId.HasValue &&
                item.SemanticEvidenceHash.Length > 0)
            .ToDictionary(item => item.AuthorityResourceId!.Value);
        var exceptionStates = governanceSnapshot.ExceptionStates
            .Concat(insightResults
                .Where(IsStoredInsightException)
                .Select(x =>
                {
                    var item = deferredInsightEvidence.GetValueOrDefault(x.Id);
                    var binding = bindDeferredEvidence && item is { RelatedResourceIds.Count: 1 }
                        ? ScheduledGovernanceDeferredInsightReview.BindEvidence(
                            item.ProjectId, item.ItemKey, item.RelatedResourceIds[0], item.SemanticEvidenceHash)
                        : null;
                    return new GovernanceExceptionStateResult(
                        $"insight:{x.Id:D}",
                        "ConversationInsight",
                        x.PromotionStatus.ToString(),
                        x.PromotionStatus switch
                        {
                            ConversationPromotionStatus.HostBlocked => 3,
                            ConversationPromotionStatus.RequiresUserDecision => 2,
                            _ => 1
                        })
                    {
                        ScheduledBindingFingerprint = binding,
                        EvidenceFingerprint = item?.SemanticEvidenceHash ?? GovernanceExceptionIdentity.Hash(new
                        {
                            x.ProjectId,
                            x.Title,
                            x.Content,
                            x.Summary,
                            x.SourceRef,
                            tags = x.Tags.Order().ToArray(),
                            x.Importance,
                            x.Confidence,
                            x.PromotedMemoryId
                        })
                    };
                }))
            .Concat(fullGovernancePlan.Items
                .Where(GovernanceExceptionIdentity.RequiresHumanDecision)
                .Select(GovernanceExceptionIdentity.FromCandidate))
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(x => x.Severity).First())
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .ToArray();
        var result = new KnowledgeReviewResult(
            projects,
            retention,
            sharedPage,
            preferencePage,
            discussionPage,
            workItemPage,
            insightPage,
            actionPage,
            proposalPage,
            governanceRunId,
            request.IsReReview,
            pagination,
            convergence)
        {
            DurableMemoryCoverage = governanceSnapshot.Coverage,
            ProjectKnowledgeGovernance = new KnowledgeGovernanceSectionResult(projectGovernancePage, projectGovernancePageInfo),
            SharedKnowledgeGovernance = new KnowledgeGovernanceSectionResult(sharedGovernancePage, sharedGovernancePageInfo),
            GovernancePlan = fullGovernancePlan.Items,
            GovernanceCoverage = fullGovernancePlan.Coverage,
            SkillGovernance = fullGovernancePlan.SkillGovernance,
            QuarantinedCount = fullGovernancePlan.Retention.QuarantinedCount,
            DeleteEligibleCount = fullGovernancePlan.Retention.DeleteEligibleCount,
            DeleteMaturedCount = fullGovernancePlan.Retention.DeleteMaturedCount,
            AutoDeletedCount = 0,
            DeleteCancelledCount = fullGovernancePlan.Retention.DeleteCancelledCount,
            TombstonedCount = 0,
            SemanticAutoResolvedCount = 0,
            RemainingHumanDecisionCount = userDecisionCount,
            UnresolvedHumanDecisionCount = userDecisionCount,
            ResolvedHumanDecisionCount = fullGovernancePlan.ResolvedHumanDecisionCount,
            NewlyResolvedHumanDecisionCount = fullGovernancePlan.NewlyResolvedHumanDecisionCount,
            ReopenedHumanDecisionCount = fullGovernancePlan.ReopenedHumanDecisionCount,
            ProtectedRetentionCount = fullGovernancePlan.Retention.ProtectedRetentionCount,
            CandidateCount = candidateCount,
            ExecutionActionableCount = fullGovernancePlan.GovernanceActionableCount,
            GovernedExceptionCount = deferredCount + userDecisionCount + hostBlockedCount,
            GovernedExceptionStates = exceptionStates,
            ReceiptContractIdentity = request.ReceiptContractIdentity,
            Convergence = convergence with
            {
                GovernanceActionableCount = fullGovernancePlan.GovernanceActionableCount,
                BusinessWorkItemActionableCount = fullGovernancePlan.BusinessWorkItemActionableCount,
                GovernedExceptionCount = deferredCount + userDecisionCount + hostBlockedCount,
                CandidateCount = candidateCount,
                ExecutionActionableCount = fullGovernancePlan.GovernanceActionableCount
            }
        };
        await runReceipts.RecordReviewAsync(result, startedAt, cancellationToken);
        return result;
    }

    private async Task<AccessibleProjectResult[]> ResolveReviewProjectsAsync(
        IReadOnlyList<string>? requestedProjectIds, CancellationToken cancellationToken)
    {
        var resolved = await governanceScope.ResolveAsync(requestedProjectIds, cancellationToken);
        if (requestedProjectIds?.Any(id => !string.IsNullOrWhiteSpace(id)) == true && resolved.Any(x => !x.CanRead))
        {
            throw new UnauthorizedAccessException("Knowledge review requires read grants for every requested project.");
        }

        var readable = resolved.Where(x => x.CanRead).ToArray();
        if (readable.Length == 0)
        {
            throw new InvalidOperationException("No readable ProjectId is available for the knowledge review.");
        }

        // Durable coverage and retention both include Shared even when it was not selected.
        var shared = resolved.SingleOrDefault(x => ProjectContext.IsShared(x.ProjectId)) ??
            (await governanceScope.ResolveAsync([ProjectContext.SharedProjectId], cancellationToken)).Single();
        if (!shared.CanRead)
        {
            throw new UnauthorizedAccessException("Knowledge review requires a read grant for the Shared project.");
        }

        return readable;
    }

    private static async Task<IReadOnlyList<T>> LoadAllAsync<T>(
        Func<int, int, Task<IReadOnlyList<T>>> loadPage,
        int pageSize = PageSize)
    {
        var results = new List<T>();
        for (var offset = 0; ; offset += pageSize)
        {
            var page = await loadPage(offset, pageSize);
            results.AddRange(page);
            if (page.Count < pageSize)
            {
                return results;
            }
        }
    }

    private static T[] Page<T>(IReadOnlyList<T> values, int offset, int limit)
        => values.Skip(offset).Take(limit).ToArray();

    private static KnowledgeReviewPageResult PageInfo<T>(IReadOnlyList<T> page, int totalCount, int offset, int limit)
        => new(offset, limit, page.Count, totalCount, offset + page.Count < totalCount);

    private static string? BuildContinuation(string snapshotToken, string section, int offset, int returnedCount, int totalCount)
        => offset + returnedCount < totalCount
            ? $"{snapshotToken}:{section}:{offset + returnedCount}"
            : null;

    private static bool IsStoredInsightException(ConversationInsightResult insight)
        => insight.PromotionStatus is ConversationPromotionStatus.Deferred or
            ConversationPromotionStatus.RequiresUserDecision or ConversationPromotionStatus.HostBlocked;

    private static int CountCandidates(FullGovernanceCoverageResult coverage)
        => coverage.ProjectCoverage.CandidateCount + coverage.HierarchyCoverage.CandidateCount +
           coverage.MemoryCoverage.CandidateCount + coverage.PreferenceCoverage.CandidateCount +
           coverage.ArtifactCoverage.CandidateCount + coverage.DiscussionCoverage.CandidateCount +
           coverage.WorkItemCoverage.CandidateCount + coverage.InsightCoverage.CandidateCount +
           coverage.SuggestedActionCoverage.CandidateCount + coverage.ProposalCoverage.CandidateCount +
           coverage.SkillCoverage.CandidateCount + coverage.LogCoverage.CandidateCount;

    internal static KnowledgeReviewConvergenceResult BuildConvergence(
        bool isReReview,
        bool coverageComplete,
        bool hasMore,
        int actionableItemCount,
        int deferredCount,
        int requiresUserDecisionCount,
        int hostBlockedCount,
        int workItemActionableCount = 0,
        int excludedGovernanceTrackerCount = 0,
        int? governanceActionableCount = null)
    {
        var exceptionCount = deferredCount + requiresUserDecisionCount + hostBlockedCount;
        var convergenceActionableCount = governanceActionableCount ?? actionableItemCount;
        var converged = isReReview && coverageComplete && !hasMore && convergenceActionableCount == 0;
        var status = converged
            ? exceptionCount > 0 ? "ConvergedWithExceptions" : "Converged"
            : convergenceActionableCount > 0
                ? "ExecutionRequired"
                : !coverageComplete || hasMore
                    ? "CoverageIncomplete"
                    : "ReReviewRequired";
        return new KnowledgeReviewConvergenceResult(status, actionableItemCount, !converged, converged)
        {
            CoverageComplete = coverageComplete,
            DeferredCount = deferredCount,
            RequiresUserDecisionCount = requiresUserDecisionCount,
            HostBlockedCount = hostBlockedCount,
            WorkItemActionableCount = workItemActionableCount,
            ExecutionActionableCount = convergenceActionableCount,
            GovernedExceptionCount = exceptionCount,
            ExcludedGovernanceTrackerCount = excludedGovernanceTrackerCount
        };
    }

    private static string NormalizeGovernanceRunId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Guid.NewGuid().ToString("D");
        }

        var normalized = value.Trim();
        if (normalized.StartsWith(MemoryManifestService.StoragePrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Metadata manifests are not governance runs.");
        if (normalized.Length > 128)
        {
            throw new InvalidOperationException("GovernanceRunId must not exceed 128 characters.");
        }

        return normalized;
    }
}
