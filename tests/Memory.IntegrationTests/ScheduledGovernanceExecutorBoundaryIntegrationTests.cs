using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class ScheduledGovernanceExecutorBoundaryIntegrationTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Unexpected_receipt_failures_distinguish_pre_execution_from_uncertain_outcome()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
        var actorAccessor = services.GetRequiredService<IRequestActorAccessor>();
        actorAccessor.Current = ScheduledActor(user);
        var projectId = $"scheduled-receipt-failure-{Guid.NewGuid():N}";

        foreach (var failedEvent in new[] { "BatchReceived", "BatchCompleted" })
        {
            var runId = $"receipt-failure-{Guid.NewGuid():N}";
            var review = await services.GetRequiredService<IKnowledgeReviewService>()
                .ReviewAsync(ScheduledReviewRequest(projectId, runId), CancellationToken.None);
            await RecordReversibleDecisionAsync(services, review);
            var interceptor = new FailFirstReceiptSave(failedEvent);
            var options = new DbContextOptionsBuilder<MemoryDbContext>(
                services.GetRequiredService<DbContextOptions<MemoryDbContext>>()).AddInterceptors(interceptor).Options;
            await using var executionDb = new MemoryDbContext(options);
            var receipts = new GovernanceRunReceiptService(
                executionDb, actorAccessor, services.GetRequiredService<TimeProvider>());
            var executor = ActivatorUtilities.CreateInstance<GovernanceBatchExecutor>(services, executionDb, receipts);
            var request = new GovernanceBatchExecuteRequest(
                runId, [projectId], review.DurableMemoryCoverage!.SnapshotToken, MaxMutations: 1,
                MaxDurationSeconds: 60, DryRun: true, ExecutionMode: GovernanceBatchExecutionMode.Scheduled)
            {
                ReceiptContractIdentity = CurrentScheduledReceiptIdentity()
            };

            var execute = () => executor.ExecuteAsync(request, CancellationToken.None);
            await execute.Should().ThrowAsync<InvalidOperationException>().WithMessage("Injected receipt save failure");

            var receipt = await receipts.GetAsync(runId, CancellationToken.None);
            var coreCompleted = failedEvent == "BatchCompleted";
            receipt!.Status.Should().Be(coreCompleted ? "Stopped" : "Failed");
            receipt.LatestBatch!.FailurePhase.Should().Be(coreCompleted ? "OutcomeUnknown" : "PreExecutionUnhandled");
            receipt.LatestBatch.StoppedReason.Should().Be(coreCompleted ? "UnknownResult" : "UnhandledExecutionFailure");
            receipt.LatestBatch.Executed.Should().BeFalse();
            receipt.LatestBatch.RequiresReReview.Should().BeTrue();
            (await db.GovernanceRunReceipts.AnyAsync(x => x.GovernanceRunId == runId && x.EventType == failedEvent))
                .Should().BeFalse("the recovery save must not flush the failed receipt");
            (await db.GovernanceBatchRuns.AnyAsync(x => x.GovernanceRunId == runId)).Should().Be(coreCompleted);
        }
    }

    private sealed class FailFirstReceiptSave(string eventType) : SaveChangesInterceptor
    {
        private bool failed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!failed && eventData.Context!.ChangeTracker.Entries<GovernanceRunReceipt>()
                .Any(x => x.State == EntityState.Added && x.Entity.EventType == eventType))
            {
                failed = true;
                throw new InvalidOperationException("Injected receipt save failure");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [DockerRequiredFact]
    public async Task Scheduled_Executor_Rechecks_Canonical_WorkItem_Eligibility_Before_Mutation()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        actorAccessor.Current = ScheduledActor(user);

        var projectId = $"scheduled-boundary-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var workItem = new ProjectWorkItem
        {
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ProjectId = projectId,
            Title = "Completed work item with an incomplete checklist",
            Description = "The checklist mismatch is intentionally not an automation authority.",
            Status = ProjectWorkItemStatus.Completed,
            CompletedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        workItem.ChecklistItems.Add(new ProjectWorkItemChecklistItem
        {
            WorkItemId = workItem.Id,
            Content = "Requires an explicit human decision",
            IsCompleted = false,
            SortOrder = 0,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.ProjectWorkItems.Add(workItem);
        await db.SaveChangesAsync();

        var runId = $"scheduled-boundary-{Guid.NewGuid():N}";
        var reviewService = scope.ServiceProvider.GetRequiredService<IKnowledgeReviewService>();
        var review = await reviewService.ReviewAsync(
            ScheduledReviewRequest(projectId, runId),
            CancellationToken.None);
        await RecordReversibleDecisionAsync(scope.ServiceProvider, review);
        review.GovernancePlan.Should().Contain(x =>
            x.ItemKind == GovernanceItemKind.WorkItem &&
            x.RecommendedAction == GovernanceBatchActionType.WorkItemReconcile.ToString());

        var executor = scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>();
        var request = new GovernanceBatchExecuteRequest(
            runId,
            [projectId],
            review.DurableMemoryCoverage!.SnapshotToken,
            MaxMutations: 100,
            MaxDurationSeconds: 60,
            AllowedActionTypes: [GovernanceBatchActionType.WorkItemReconcile],
            MaxRiskLevel: GovernanceBatchRiskLevel.Low,
            DryRun: true,
            AllowHardDelete: false,
            ExecutionMode: GovernanceBatchExecutionMode.Scheduled)
        {
            ReceiptContractIdentity = CurrentScheduledReceiptIdentity()
        };
        var preview = await executor.ExecuteAsync(request, CancellationToken.None);
        preview.ErrorCode.Should().Be(GovernanceBatchErrorCode.None);

        var run = await db.GovernanceBatchRuns.SingleAsync(x => x.GovernanceRunId == runId);
        var plan = JsonNode.Parse(run.PlanJson)?.AsArray()
            ?? throw new InvalidOperationException("Persisted governance plan is invalid.");
        var workItemPlan = plan.Single(node =>
            node is JsonObject json &&
            string.Equals(json["kind"]?.GetValue<string>(), nameof(GovernanceItemKind.WorkItem), StringComparison.Ordinal))!;

        // Simulate a legacy or tampered plan whose broad flags appear executable.
        // The canonical kind remains WorkItem and must be re-evaluated at mutation time.
        workItemPlan["requiresExplicitApproval"] = false;
        workItemPlan["isReversible"] = true;
        workItemPlan["riskLevel"] = (int)GovernanceBatchRiskLevel.Low;
        workItemPlan["semanticConfidence"] = 0.99m;
        run.PlanJson = plan.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var proposalCountBefore = await db.ConversationInsights.CountAsync(x =>
            x.TenantId == user.TenantId &&
            x.OwnerUserId == user.Id &&
            x.SourceSystem == ChatGptProposalService.SourceSystem &&
            x.Tags.Contains("chatgpt-proposal"));
        var result = await executor.ExecuteAsync(request with { DryRun = false }, CancellationToken.None);

        result.ErrorCode.Should().Be(GovernanceBatchErrorCode.None, result.StoppedReason);
        result.AppliedCount.Should().Be(0);
        result.Items.Should().Contain(x =>
            x.ItemKind == nameof(GovernanceItemKind.WorkItem) &&
            x.Disposition == GovernanceBatchItemDisposition.RequiresUserDecision &&
            x.Summary.Contains("integrity validation failed", StringComparison.Ordinal));
        result.Items.SelectMany(x => x.ProposalIds).Should().BeEmpty();
        result.AuditIds.Should().NotBeEmpty("the fail-closed decision must remain auditable");

        var persistedWorkItem = await db.ProjectWorkItems.AsNoTracking().SingleAsync(x => x.Id == workItem.Id);
        persistedWorkItem.Status.Should().Be(ProjectWorkItemStatus.Completed);
        persistedWorkItem.ArchivedAt.Should().BeNull();
        (await db.ConversationInsights.CountAsync(x =>
            x.TenantId == user.TenantId &&
            x.OwnerUserId == user.Id &&
            x.SourceSystem == ChatGptProposalService.SourceSystem &&
            x.Tags.Contains("chatgpt-proposal")))
            .Should().Be(proposalCountBefore);
        (await db.SecurityAuditEvents.CountAsync(x => result.AuditIds.Contains(x.Id)))
            .Should().BeGreaterThan(0);
    }

    [DockerRequiredTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Scheduled_Executor_Allows_Only_Deterministic_Reversible_Retention_Quarantine(
        bool replayDuringReview, bool verifyImmediateReplay)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        actorAccessor.Current = ScheduledActor(user);

        var projectId = $"scheduled-valid-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var memory = new MemoryItem
        {
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ProjectId = projectId,
            ExternalKey = $"scheduled-valid:{Guid.NewGuid():N}",
            Scope = MemoryScope.Project,
            MemoryType = MemoryType.Episode,
            Title = "Deterministic disposable episode",
            Content = "A bounded test-only retention candidate.",
            Summary = "Deterministic disposable episode.",
            SourceType = "test",
            SourceRef = "integration://scheduled-valid",
            Tags = ["synthetic-disposable"],
            Importance = 0.10m,
            Confidence = 0.20m,
            Status = MemoryStatus.Active,
            MetadataJson = "{}",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.MemoryItems.Add(memory);
        await db.SaveChangesAsync();

        var runId = $"scheduled-valid-{Guid.NewGuid():N}";
        var review = await scope.ServiceProvider.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
            ScheduledReviewRequest(projectId, runId),
            CancellationToken.None);
        await RecordReversibleDecisionAsync(scope.ServiceProvider, review);
        review.GovernancePlan.Should().Contain(x =>
            x.ItemKind == GovernanceItemKind.Retention &&
            x.AuthorityResourceId == memory.Id &&
            x.RecommendedAction == GovernanceBatchActionType.Quarantine.ToString());

        var request = new GovernanceBatchExecuteRequest(
            runId,
            [projectId],
            review.DurableMemoryCoverage!.SnapshotToken,
            MaxMutations: 100,
            MaxDurationSeconds: 60,
            AllowedActionTypes: [GovernanceBatchActionType.Quarantine],
            MaxRiskLevel: GovernanceBatchRiskLevel.Low,
            AllowHardDelete: false,
            ExecutionMode: GovernanceBatchExecutionMode.Scheduled)
        {
            ReceiptContractIdentity = CurrentScheduledReceiptIdentity()
        };
        var scheduled = scope.ServiceProvider.GetRequiredService<IScheduledGovernanceService>();
        var initialReceipt = await scheduled.GetReceiptAsync(runId, default, includeReliabilityHistory: false);
        var result = await scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>()
            .ExecuteAsync(request, CancellationToken.None);

        result.ErrorCode.Should().Be(GovernanceBatchErrorCode.None, result.StoppedReason);
        result.Items.Should().Contain(x =>
            x.ItemKind == nameof(GovernanceItemKind.Retention) &&
            x.ResourceId == memory.Id &&
            x.ActionType == GovernanceBatchActionType.Quarantine &&
            x.Disposition == GovernanceBatchItemDisposition.Applied);
        result.QuarantinedCount.Should().Be(1);
        (await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id)).Status
            .Should().Be(MemoryStatus.Archived);
        (await db.MemoryRetentionStates.AsNoTracking().SingleAsync(x => x.ResourceId == memory.Id))
            .LifecycleStatus.Should().Be("Eligible");

        var receipts = scope.ServiceProvider.GetRequiredService<IGovernanceRunReceiptService>();
        var completed = (await receipts.GetAsync(runId, default))!;
        completed.LatestBatch.Should().NotBeNull();
        completed.LatestBatch!.Executed.Should().BeTrue();
        completed.LatestBatch.RequiresReReview.Should().BeTrue();
        var afterBatch = await scheduled.GetReceiptAsync(runId, default, includeReliabilityHistory: false);
        afterBatch.Decision.Should().BeNull();
        afterBatch.Outcome.Should().Be("ReReviewRequired");
        if (verifyImmediateReplay)
        {
            // The A1 verifier must be able to bind the first batch, then read the durable replay before re-review.
            initialReceipt.LatestBatchReceived.Should().BeFalse();
            initialReceipt.Applied.Should().Be(0);
            initialReceipt.AuditIds.Should().BeEmpty();
            afterBatch.ReceiptId.Should().NotBe(initialReceipt.ReceiptId);
            afterBatch.Status.Should().Be("Completed");
            afterBatch.Terminal.Should().BeTrue();
            afterBatch.LatestBatchReceived.Should().BeTrue();
            afterBatch.IsReplay.Should().BeFalse();
            afterBatch.InitialSnapshotToken.Should().Be(result.SnapshotToken);
            afterBatch.FinalSnapshotToken.Should().Be(result.SnapshotToken);
            afterBatch.StoppedReason.Should().Be(result.StoppedReason);
            afterBatch.Applied.Should().Be(result.AppliedCount);
            afterBatch.Failed.Should().Be(result.FailedCount);
            afterBatch.Quarantined.Should().Be(result.QuarantinedCount);
            afterBatch.SemanticAutoResolved.Should().Be(result.SemanticAutoResolvedCount);
            afterBatch.AuditIds.Should().NotBeEmpty().And.BeEquivalentTo(result.AuditIds);

            var replay = await scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>()
                .ExecuteAsync(request, default);
            replay.Should().BeEquivalentTo(result with { IsReplay = true });
            var replayReceipt = await scheduled.GetReceiptAsync(runId, default, includeReliabilityHistory: false);
            replayReceipt.ReceiptId.Should().NotBe(afterBatch.ReceiptId);
            replayReceipt.IsReplay.Should().BeTrue();
            replayReceipt.Status.Should().Be("Completed");
            replayReceipt.Outcome.Should().Be(afterBatch.Outcome);
            replayReceipt.RequestIdentityHash.Should().Be(afterBatch.RequestIdentityHash);
            replayReceipt.AuditIds.Should().BeEquivalentTo(afterBatch.AuditIds);
            replayReceipt.Applied.Should().Be(afterBatch.Applied);
            replayReceipt.Quarantined.Should().Be(afterBatch.Quarantined);

            actorAccessor.Current = actorAccessor.Current with { AllowedProjectIds = [projectId] };
            var verifiedReReview = await scheduled.ReviewAsync(new(runId, IsReReview: true), default);
            verifiedReReview.Decision.Should().Be(ScheduledGovernanceDecision.NoOpConverged);
            verifiedReReview.CountInvariant.Satisfied.Should().BeTrue();
            var finalReceipt = await scheduled.GetReceiptAsync(runId, default, includeReliabilityHistory: true);
            finalReceipt.ReceiptId.Should().NotBe(initialReceipt.ReceiptId).And.NotBe(replayReceipt.ReceiptId);
            finalReceipt.Terminal.Should().BeTrue();
            finalReceipt.Decision.Should().Be(verifiedReReview.Decision);
            finalReceipt.Outcome.Should().Be(verifiedReReview.Decision.ToString());
            finalReceipt.FinalSnapshotToken.Should().Be(verifiedReReview.SnapshotToken);
            finalReceipt.LatestBatchReceived.Should().BeTrue();
            finalReceipt.RequestIdentityHash.Should().Be(replayReceipt.RequestIdentityHash);
            finalReceipt.AuditIds.Should().BeEquivalentTo(replayReceipt.AuditIds);
            finalReceipt.Applied.Should().Be(replayReceipt.Applied);
            finalReceipt.Failed.Should().Be(replayReceipt.Failed);
            finalReceipt.Quarantined.Should().Be(replayReceipt.Quarantined);
            finalReceipt.SemanticAutoResolved.Should().Be(replayReceipt.SemanticAutoResolved);
            (await db.GovernanceBatchExecutions.AsNoTracking().CountAsync(x =>
                x.Run!.GovernanceRunId == runId)).Should().Be(1);
            return;
        }

        actorAccessor.Current = actorAccessor.Current with { AllowedProjectIds = [projectId] };
        var reviewRequest = new ScheduledGovernanceReviewRequest(runId, IsReReview: true);
        var reReviewStartedAt = DateTimeOffset.UtcNow;
        await receipts.RecordReviewStartedAsync(runId, reReviewStartedAt, CurrentScheduledReceiptIdentity(), default, isReReview: true);
        var running = await scheduled.GetReceiptAsync(runId, default, includeReliabilityHistory: false);
        running.Status.Should().Be("Running");
        running.Terminal.Should().BeFalse();
        running.Decision.Should().BeNull();
        if (replayDuringReview)
        {
            await receipts.RecordExecutionAsync(request, result with { IsReplay = true }, DateTimeOffset.UtcNow, default);
            var replayWhileRunning = await scheduled.GetReceiptAsync(runId, default, includeReliabilityHistory: false);
            replayWhileRunning.IsReplay.Should().BeTrue();
            replayWhileRunning.Status.Should().Be("Running");
            replayWhileRunning.Outcome.Should().Be("Running");
            replayWhileRunning.Terminal.Should().BeFalse();
            replayWhileRunning.Decision.Should().BeNull();
        }
        await receipts.RecordReviewStoppedAsync(runId, reReviewStartedAt, "Stopped", "OperationCanceled",
            "KnowledgeReview", CurrentScheduledReceiptIdentity(), default, isReReview: true);
        var stopped = await scheduled.GetReceiptAsync(runId, default, includeReliabilityHistory: false);
        stopped.Status.Should().Be("Stopped");
        stopped.Outcome.Should().Be("Stopped");
        stopped.StoppedReason.Should().Be("OperationCanceled");
        stopped.Decision.Should().BeNull();
        var reReview = await scheduled.ReviewAsync(reviewRequest, default);
        reReview.Decision.Should().Be(ScheduledGovernanceDecision.NoOpConverged);

        var finalized = await scheduled.GetReceiptAsync(runId, default, includeReliabilityHistory: false);
        finalized.Decision.Should().Be(reReview.Decision);
        finalized.Outcome.Should().Be(reReview.Decision.ToString());
        finalized.Terminal.Should().BeTrue();
        finalized.FinalSnapshotToken.Should().Be(reReview.SnapshotToken);
        finalized.LatestBatchReceived.Should().BeTrue();
        finalized.RequestIdentityHash.Should().Be(afterBatch.RequestIdentityHash);

        var staleRequest = await scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>()
            .ExecuteAsync(request, default);
        staleRequest.ErrorCode.Should().Be(GovernanceBatchErrorCode.ReReviewRequired);

        (await db.GovernanceBatchExecutions.AsNoTracking().CountAsync(x =>
            x.Run!.GovernanceRunId == runId)).Should().Be(1);
        if (replayDuringReview)
            return;

        // Publish an already concluded batch replay after the new review, as can
        // happen when receipt delivery arrives out of order.
        await receipts.RecordExecutionAsync(request, result with { IsReplay = true }, DateTimeOffset.UtcNow, default);
        var afterReplay = await scheduled.GetReceiptAsync(runId, default, includeReliabilityHistory: false);
        afterReplay.IsReplay.Should().BeTrue();
        afterReplay.Decision.Should().Be(reReview.Decision);
        afterReplay.Outcome.Should().Be(reReview.Decision.ToString());
        afterReplay.FinalSnapshotToken.Should().Be(reReview.SnapshotToken);
        afterReplay.RequestIdentityHash.Should().Be(afterBatch.RequestIdentityHash);
        afterReplay.AuditIds.Should().Contain(result.AuditIds);
        afterReplay.Applied.Should().Be(afterBatch.Applied);
    }

    [DockerRequiredTheory]
    [InlineData(MemoryStatus.Active, "unchanged")]
    [InlineData(MemoryStatus.Archived, "unchanged")]
    [InlineData(MemoryStatus.Active, "restored")]
    [InlineData(MemoryStatus.Active, "cancelled")]
    public async Task Distinct_scheduled_runs_respect_live_quarantine_state(MemoryStatus initialStatus, string interveningChange)
    {
        var factory = environment.GetFactory();
        using var firstScope = factory.Services.CreateScope();
        using var secondScope = factory.Services.CreateScope();
        var db = firstScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.AsNoTracking().SingleAsync(row => row.Username == "contract-test-admin");
        var actor = ScheduledActor(user);
        firstScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = actor;
        secondScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = actor;
        var projectId = $"overlapping-quarantine-{Guid.NewGuid():N}";
        var target = CreateRetentionCandidate(user, projectId);
        target.Status = initialStatus;
        db.MemoryItems.Add(target);
        await db.SaveChangesAsync();

        async Task<GovernanceBatchExecuteRequest> FreezeAsync(IServiceProvider services)
        {
            var runId = $"quarantine-overlap-{Guid.NewGuid():N}";
            var review = await services.GetRequiredService<IKnowledgeReviewService>()
                .ReviewAsync(ScheduledReviewRequest(projectId, runId), default);
            await RecordReversibleDecisionAsync(services, review);
            review.GovernancePlan.Should().Contain(item => item.AuthorityResourceId == target.Id &&
                item.RecommendedAction == GovernanceBatchActionType.Quarantine.ToString());
            return new(runId, [projectId], review.DurableMemoryCoverage!.SnapshotToken,
                AllowedActionTypes: [GovernanceBatchActionType.Quarantine], MaxRiskLevel: GovernanceBatchRiskLevel.Low,
                ExecutionMode: GovernanceBatchExecutionMode.Scheduled)
            {
                ReceiptContractIdentity = CurrentScheduledReceiptIdentity()
            };
        }

        var first = await FreezeAsync(firstScope.ServiceProvider);
        var second = await FreezeAsync(secondScope.ServiceProvider);
        var afterCancellation = interveningChange == "cancelled" ? await FreezeAsync(firstScope.ServiceProvider) : null;
        var secondDb = secondScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        (await secondDb.MemoryItems.SingleAsync(row => row.Id == target.Id)).Status.Should().Be(initialStatus);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pauseSecond = new AsyncLocal<bool>();
        var planValidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "ContextHub.Governance",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
            ActivityStarted = activity =>
            {
                if (pauseSecond.Value && activity.OperationName == "governance.batch.terminal-items")
                {
                    planValidated.TrySetResult();
                    release.Task.WaitAsync(deadline.Token).GetAwaiter().GetResult();
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        var pending = Task.Run(async () =>
        {
            pauseSecond.Value = true;
            return await secondScope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>()
                .ExecuteAsync(second, deadline.Token);
        });
        MemoryRetentionState applied;
        int revisionCount;
        GovernanceBatchExecuteResult secondExecution;
        try
        {
            await planValidated.Task.WaitAsync(deadline.Token);
            var firstExecution = await firstScope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>()
                .ExecuteAsync(first, deadline.Token);
            firstExecution.QuarantinedCount.Should().Be(1);
            if (interveningChange == "restored")
            {
                firstScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = GenericAdminActor(user);
                await firstScope.ServiceProvider.GetRequiredService<IMemoryService>().ArchiveAsync(
                    new(target.Id, projectId, Archived: false), deadline.Token);
                // Represent a settled restore after its background reindex has finished.
                (await db.MemoryJobs.Where(job => job.TenantId == user.TenantId && job.OwnerUserId == user.Id &&
                        job.ProjectId == projectId && job.Status == MemoryJobStatus.Pending)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.Status, MemoryJobStatus.Completed), deadline.Token))
                    .Should().Be(1);
            }
            if (interveningChange == "cancelled")
            {
                var tags = target.Tags;
                target.Tags = [.. tags, "legal-hold"];
                await db.SaveChangesAsync(deadline.Token);
                await firstScope.ServiceProvider.GetRequiredService<IAutonomousRetentionService>()
                    .ReviewAsync([projectId], $"cancel-{Guid.NewGuid():N}", deadline.Token);
                target.Tags = tags;
                await db.SaveChangesAsync(deadline.Token);
            }
            applied = await db.MemoryRetentionStates.AsNoTracking().SingleAsync(state => state.ResourceId == target.Id);
            revisionCount = await db.MemoryItemRevisions.AsNoTracking().CountAsync(revision => revision.MemoryItemId == target.Id);
        }
        finally
        {
            release.TrySetResult();
            secondExecution = await pending.WaitAsync(deadline.Token);
        }

        secondExecution.ErrorCode.Should().Be(GovernanceBatchErrorCode.None);
        secondExecution.QuarantinedCount.Should().Be(0);
        var skipped = secondExecution.Items.Single(item => item.ResourceId == target.Id);
        var expectedDisposition = interveningChange == "unchanged" ? GovernanceBatchItemDisposition.NoOp : GovernanceBatchItemDisposition.Deferred;
        skipped.Disposition.Should().Be(expectedDisposition);
        (await db.SecurityAuditEvents.AsNoTracking().Where(row => skipped.AuditIds.Contains(row.Id))
            .Select(row => row.Outcome).ToListAsync()).Should().Equal(expectedDisposition.ToString());
        var final = await db.MemoryRetentionStates.AsNoTracking().SingleAsync(state => state.ResourceId == target.Id);
        final.LifecycleStatus.Should().Be(interveningChange == "unchanged" ? "Eligible" : "Cancelled");
        final.QuarantinedAt.Should().Be(applied.QuarantinedAt);
        final.DeleteEligibleAt.Should().Be(interveningChange == "unchanged" ? applied.DeleteEligibleAt : null);
        var memory = await db.MemoryItems.AsNoTracking().SingleAsync(row => row.Id == target.Id);
        memory.Status.Should().Be(interveningChange == "restored" ? MemoryStatus.Active : MemoryStatus.Archived);
        (await db.MemoryItemRevisions.AsNoTracking().CountAsync(revision => revision.MemoryItemId == target.Id))
            .Should().Be(revisionCount);

        if (afterCancellation is not null)
        {
            var laterExecution = await firstScope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>()
                .ExecuteAsync(afterCancellation, deadline.Token);
            laterExecution.ErrorCode.Should().Be(GovernanceBatchErrorCode.None);
            laterExecution.QuarantinedCount.Should().Be(0);
            (await db.MemoryRetentionStates.AsNoTracking().SingleAsync(state => state.ResourceId == target.Id))
                .Should().BeEquivalentTo(final);

            await firstScope.ServiceProvider.GetRequiredService<IAutonomousRetentionService>()
                .ReviewAsync([projectId], $"fresh-{Guid.NewGuid():N}", deadline.Token);
            var reviewed = await db.MemoryRetentionStates.AsNoTracking().SingleAsync(state => state.ResourceId == target.Id);
            reviewed.LifecycleStatus.Should().Be("Eligible");
            reviewed.DeleteEligibleAt.Should().BeAfter(DateTimeOffset.UtcNow);
        }
    }

    [DockerRequiredFact]
    public async Task Scheduled_Executor_Requires_Scheduled_Capability_And_Current_Receipt_Identity()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var projectId = $"scheduled-capability-{Guid.NewGuid():N}";
        var memory = CreateRetentionCandidate(user, projectId);
        db.MemoryItems.Add(memory);
        await db.SaveChangesAsync();

        var runId = $"scheduled-capability-{Guid.NewGuid():N}";
        actorAccessor.Current = GenericAdminActor(user);
        var review = await scope.ServiceProvider.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
            ScheduledReviewRequest(projectId, runId),
            CancellationToken.None);
        var request = ScheduledRequest(
            runId,
            projectId,
            review.DurableMemoryCoverage!.SnapshotToken,
            [GovernanceBatchActionType.Quarantine]);
        var executor = scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>();

        var missingCapability = await executor.ExecuteAsync(request, CancellationToken.None);

        missingCapability.ErrorCode.Should().Be(GovernanceBatchErrorCode.SchemaCapabilityMismatch);
        missingCapability.AppliedCount.Should().Be(0);
        missingCapability.Items.Should().BeEmpty();
        (await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id)).Status
            .Should().Be(MemoryStatus.Active);

        actorAccessor.Current = ScheduledActor(user);
        var missingDecision = await executor.ExecuteAsync(request, CancellationToken.None);
        missingDecision.ErrorCode.Should().Be(GovernanceBatchErrorCode.ReReviewRequired);
        missingDecision.AppliedCount.Should().Be(0);

        var downgradedMode = await executor.ExecuteAsync(
            request with { ExecutionMode = GovernanceBatchExecutionMode.Manual },
            CancellationToken.None);
        downgradedMode.ErrorCode.Should().Be(GovernanceBatchErrorCode.SchemaCapabilityMismatch);
        downgradedMode.AppliedCount.Should().Be(0);
        downgradedMode.Items.Should().BeEmpty();

        var undefinedMode = await executor.ExecuteAsync(
            request with { ExecutionMode = (GovernanceBatchExecutionMode)999 },
            CancellationToken.None);
        undefinedMode.ErrorCode.Should().Be(GovernanceBatchErrorCode.SchemaCapabilityMismatch);
        undefinedMode.AppliedCount.Should().Be(0);
        undefinedMode.Items.Should().BeEmpty();
        (await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id)).Status
            .Should().Be(MemoryStatus.Active);

        var staleIdentity = request with
        {
            GovernanceRunId = $"scheduled-stale-identity-{Guid.NewGuid():N}",
            ReceiptContractIdentity = new GovernanceReceiptContractIdentity("stale", "stale", "stale")
        };
        var staleContract = await executor.ExecuteAsync(staleIdentity, CancellationToken.None);

        staleContract.ErrorCode.Should().Be(GovernanceBatchErrorCode.SchemaCapabilityMismatch);
        staleContract.AppliedCount.Should().Be(0);
        staleContract.Items.Should().BeEmpty();
        (await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id)).Status
            .Should().Be(MemoryStatus.Active);
    }

    [DockerRequiredFact]
    public async Task Scheduled_Executor_Rejects_Persisted_Canonical_Dispatch_Kind_Mismatch()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = ScheduledActor(user);
        var projectId = $"scheduled-kind-tamper-{Guid.NewGuid():N}";
        var memory = CreateRetentionCandidate(user, projectId);
        db.MemoryItems.Add(memory);
        await db.SaveChangesAsync();

        var runId = $"scheduled-kind-tamper-{Guid.NewGuid():N}";
        var review = await scope.ServiceProvider.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
            ScheduledReviewRequest(projectId, runId),
            CancellationToken.None);
        await RecordReversibleDecisionAsync(scope.ServiceProvider, review);
        var request = ScheduledRequest(
            runId,
            projectId,
            review.DurableMemoryCoverage!.SnapshotToken,
            [GovernanceBatchActionType.Quarantine],
            dryRun: true);
        var executor = scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>();
        (await executor.ExecuteAsync(request, CancellationToken.None)).ErrorCode
            .Should().Be(GovernanceBatchErrorCode.None);

        var run = await db.GovernanceBatchRuns.SingleAsync(x => x.GovernanceRunId == runId);
        var plan = JsonNode.Parse(run.PlanJson)?.AsArray()
            ?? throw new InvalidOperationException("Persisted governance plan is invalid.");
        var retentionPlan = plan.Single(node =>
            node is JsonObject json &&
            string.Equals(json["kind"]?.GetValue<string>(), nameof(GovernanceItemKind.Retention), StringComparison.Ordinal));
        retentionPlan!["kind"] = nameof(GovernanceItemKind.WorkItem);
        run.PlanJson = plan.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await executor.ExecuteAsync(request with { DryRun = false }, CancellationToken.None);

        result.ErrorCode.Should().Be(GovernanceBatchErrorCode.None, result.StoppedReason);
        result.AppliedCount.Should().Be(0);
        result.Items.Should().Contain(x =>
            x.ItemKind == nameof(GovernanceItemKind.WorkItem) &&
            x.Disposition == GovernanceBatchItemDisposition.RequiresUserDecision &&
            x.Summary.Contains("canonical-dispatch-kind-mismatch", StringComparison.Ordinal));
        result.Items.SelectMany(x => x.ProposalIds).Should().BeEmpty();
        result.AuditIds.Should().NotBeEmpty();
        (await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id)).Status
            .Should().Be(MemoryStatus.Active);
    }

    [DockerRequiredFact]
    public async Task Scheduled_Executor_Rejects_Persisted_Empty_Reason_Codes()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = ScheduledActor(user);
        var projectId = $"scheduled-reason-tamper-{Guid.NewGuid():N}";
        var memory = CreateRetentionCandidate(user, projectId);
        db.MemoryItems.Add(memory);
        await db.SaveChangesAsync();

        var runId = $"scheduled-reason-tamper-{Guid.NewGuid():N}";
        var review = await scope.ServiceProvider.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
            ScheduledReviewRequest(projectId, runId),
            CancellationToken.None);
        await RecordReversibleDecisionAsync(scope.ServiceProvider, review);
        var request = ScheduledRequest(
            runId,
            projectId,
            review.DurableMemoryCoverage!.SnapshotToken,
            [GovernanceBatchActionType.Quarantine],
            dryRun: true);
        var executor = scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>();
        (await executor.ExecuteAsync(request, CancellationToken.None)).ErrorCode
            .Should().Be(GovernanceBatchErrorCode.None);

        var run = await db.GovernanceBatchRuns.SingleAsync(x => x.GovernanceRunId == runId);
        var plan = JsonNode.Parse(run.PlanJson)?.AsArray()
            ?? throw new InvalidOperationException("Persisted governance plan is invalid.");
        var retentionPlan = plan.Single(node =>
            node is JsonObject json &&
            string.Equals(json["kind"]?.GetValue<string>(), nameof(GovernanceItemKind.Retention), StringComparison.Ordinal));
        retentionPlan!["reasonCodes"] = new JsonArray();
        run.PlanJson = plan.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await executor.ExecuteAsync(request with { DryRun = false }, CancellationToken.None);

        result.ErrorCode.Should().Be(GovernanceBatchErrorCode.None, result.StoppedReason);
        result.AppliedCount.Should().Be(0);
        result.Items.Should().Contain(x =>
            x.ItemKind == nameof(GovernanceItemKind.Retention) &&
            x.Disposition == GovernanceBatchItemDisposition.RequiresUserDecision &&
            x.Summary.Contains("reason-codes", StringComparison.Ordinal));
        result.Items.SelectMany(x => x.ProposalIds).Should().BeEmpty();
        result.AuditIds.Should().NotBeEmpty();
        (await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id)).Status
            .Should().Be(MemoryStatus.Active);
    }

    [DockerRequiredFact]
    public async Task Rejected_PreDispatch_Request_Does_Not_Create_A_Receipt()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
            user.TenantId,
            user.Id,
            user.Username,
            TenantUserRole.Member,
            [SecurityScopes.MemoryRead],
            [],
            IsAuthenticated: true);
        var runId = $"scheduled-pre-dispatch-{Guid.NewGuid():N}";
        var request = new GovernanceBatchExecuteRequest(
            runId,
            ["ContextHub"],
            $"kg:{Guid.NewGuid():N}:0123456789abcdef:i0",
            ExecutionMode: GovernanceBatchExecutionMode.Scheduled);

        var action = () => scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>()
            .ExecuteAsync(request, CancellationToken.None);

        await action.Should().ThrowAsync<UnauthorizedAccessException>();
        (await db.GovernanceRunReceipts.AsNoTracking().CountAsync(x => x.GovernanceRunId == runId))
            .Should().Be(0);
    }

    [DockerRequiredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Knowledge_review_checks_explicit_and_required_shared_read_grants_before_writing(bool denyShared)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await CreateReviewGrantOwnerAsync(db);
        var allowed = $"read-grant-allowed-{Guid.NewGuid():N}";
        var denied = denyShared ? ProjectContext.SharedProjectId : $"read-grant-denied-{Guid.NewGuid():N}";
        var runId = $"read-grant-review-{Guid.NewGuid():N}";
        db.MemoryItems.Add(CreateRetentionCandidate(user, allowed));
        db.TenantProjectGrants.Add(new TenantProjectGrant
        {
            TenantId = user.TenantId,
            ProjectId = denied,
            CanRead = false,
            CanWrite = false
        });
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = GenericAdminActor(user);
        var review = scope.ServiceProvider.GetRequiredService<IKnowledgeReviewService>();
        var ids = denyShared ? new[] { allowed } : [allowed, denied];
        var invoke = () => review.ReviewAsync(new KnowledgeReviewRequest(ids, GovernanceRunId: runId), default);

        await invoke.Should().ThrowAsync<UnauthorizedAccessException>();
        (await db.KnowledgeGovernanceSnapshots.AsNoTracking().AnyAsync(x => x.GovernanceRunId == runId)).Should().BeFalse();
        (await db.MaintenanceRuns.AsNoTracking().AnyAsync(x =>
            x.TriggeredBy == $"knowledge-review:{runId}" || x.TriggeredBy == $"knowledge-review-shared:{runId}")).Should().BeFalse();
        (await db.GovernanceRunReceipts.AsNoTracking().AnyAsync(x => x.GovernanceRunId == runId)).Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Scheduled_review_filters_denied_regular_projects_from_discovery()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await CreateReviewGrantOwnerAsync(db);
        var allowed = $"scheduled-read-allowed-{Guid.NewGuid():N}";
        var denied = $"scheduled-read-denied-{Guid.NewGuid():N}";
        db.MemoryItems.AddRange(CreateRetentionCandidate(user, allowed), CreateRetentionCandidate(user, denied));
        db.TenantProjectGrants.Add(new TenantProjectGrant
        {
            TenantId = user.TenantId,
            ProjectId = denied.ToUpperInvariant(),
            CanRead = false,
            CanWrite = false
        });
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current =
            ScheduledActor(user) with { AllowedProjectIds = [allowed, denied] };
        var service = scope.ServiceProvider.GetRequiredService<IScheduledGovernanceService>();
        var runId = $"scheduled-read-grant-{Guid.NewGuid():N}";
        var result = await service.ReviewAsync(new ScheduledGovernanceReviewRequest(runId), default);
        result.ResolvedProjectIds.Should().Contain(allowed).And.NotContain(denied);
        result.ResolvedProjectIds.Count(ProjectContext.IsShared).Should().Be(1);
        var receipt = await service.GetReceiptAsync(runId, default, includeReliabilityHistory: false);
        receipt.ProjectIds.Should().Contain(allowed).And.NotContain(denied);
    }

    [DockerRequiredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Governance_snapshot_rechecks_revoked_read_grants_before_live_findings(bool revokeShared)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await CreateReviewGrantOwnerAsync(db);
        var project = $"snapshot-grant-{Guid.NewGuid():N}";
        var actor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        actor.Current = GenericAdminActor(user) with { AllowedProjectIds = [project] };
        db.MemoryItems.Add(CreateRetentionCandidate(user, project));
        await db.SaveChangesAsync();

        var runId = $"snapshot-grant-{Guid.NewGuid():N}";
        var durable = scope.ServiceProvider.GetRequiredService<IDurableMemoryGovernanceService>();
        var snapshot = await durable.GetOrCreateSnapshotAsync([project], runId, false, default);
        snapshot.FindingIds.Should().NotBeEmpty("a successful read would query the live findings overlay");

        db.TenantProjectGrants.Add(new TenantProjectGrant
        {
            TenantId = user.TenantId,
            ProjectId = revokeShared ? ProjectContext.SharedProjectId : project.ToUpperInvariant(),
            CanRead = false,
            CanWrite = false
        });
        await db.SaveChangesAsync();

        var counter = new LiveFindingReadCounter();
        var options = new DbContextOptionsBuilder<MemoryDbContext>(
            scope.ServiceProvider.GetRequiredService<DbContextOptions<MemoryDbContext>>()).AddInterceptors(counter).Options;
        await using var observerDb = new MemoryDbContext(options);
        var observer = new DurableMemoryGovernanceService(observerDb, scope.ServiceProvider.GetRequiredService<IGovernanceService>(),
            actor, scope.ServiceProvider.GetRequiredService<IClock>());

        var read = () => observer.GetSnapshotAsync(runId, snapshot.Coverage.SnapshotToken, false, false, default);
        await read.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*durable project grant*");
        var reuse = () => observer.GetOrCreateSnapshotAsync([project], runId, false, default);
        await reuse.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*durable project grant*");
        counter.Reads.Should().Be(0);
    }

    private sealed class LiveFindingReadCounter : DbCommandInterceptor
    {
        public int Reads { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("governance_findings", StringComparison.OrdinalIgnoreCase))
                Reads++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [DockerRequiredTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Governance_executor_rejects_shared_write_revocation_before_execution_or_replay(bool withSnapshot, bool replay)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await CreateReviewGrantOwnerAsync(db);
        var project = $"shared-execution-grant-{Guid.NewGuid():N}";
        var memory = CreateRetentionCandidate(user, project);
        db.MemoryItems.Add(memory);
        await db.SaveChangesAsync();
        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current =
            GenericAdminActor(user) with { AllowedProjectIds = [project] };

        var runId = $"shared-execution-grant-{Guid.NewGuid():N}";
        string? snapshotToken = null;
        if (withSnapshot)
        {
            var review = await scope.ServiceProvider.GetRequiredService<IKnowledgeReviewService>()
                .ReviewAsync(new KnowledgeReviewRequest([project], GovernanceRunId: runId), default);
            snapshotToken = review.DurableMemoryCoverage!.SnapshotToken;
        }

        var request = new GovernanceBatchExecuteRequest(runId, [project], snapshotToken,
            AllowedActionTypes: [GovernanceBatchActionType.Quarantine], ExecutionMode: GovernanceBatchExecutionMode.Interactive);
        var executor = scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>();
        if (replay)
        {
            var first = await executor.ExecuteAsync(request, default);
            first.Succeeded.Should().BeTrue(first.StoppedReason);
            (await executor.ExecuteAsync(request, default)).IsReplay.Should().BeTrue();
        }

        db.TenantProjectGrants.Add(new TenantProjectGrant
        {
            TenantId = user.TenantId,
            ProjectId = ProjectContext.SharedProjectId.ToUpperInvariant(),
            CanRead = true,
            CanWrite = false
        });
        await db.SaveChangesAsync();

        if (withSnapshot)
        {
            var readable = await scope.ServiceProvider.GetRequiredService<IDurableMemoryGovernanceService>()
                .GetSnapshotAsync(runId, snapshotToken!, false, false, default);
            readable.Coverage.SnapshotToken.Should().Be(snapshotToken);
        }

        var before = await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id);
        var receiptCount = await db.GovernanceRunReceipts.CountAsync(x => x.GovernanceRunId == runId);
        var invoke = () => executor.ExecuteAsync(request, default);
        await invoke.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*durable project grant*");
        (await db.GovernanceBatchExecutions.CountAsync(x => x.Run!.GovernanceRunId == runId)).Should().Be(replay ? 1 : 0);
        (await db.GovernanceRunReceipts.CountAsync(x => x.GovernanceRunId == runId)).Should().Be(receiptCount);
        (await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id)).Status.Should().Be(before.Status);
    }

    [DockerRequiredFact]
    public async Task Interactive_Executor_Rejects_Durable_ReadOnly_Project_Grant_Before_Mutation()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
        var projectId = $"governance-read-only-{Guid.NewGuid():N}";
        var memory = CreateRetentionCandidate(user, projectId);
        db.MemoryItems.Add(memory);
        db.TenantProjectGrants.Add(new TenantProjectGrant
        {
            TenantId = user.TenantId,
            ProjectId = projectId,
            CanRead = true,
            CanWrite = false,
            CanManageTokens = false,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        actorAccessor.Current = GenericAdminActor(user) with { AllowedProjectIds = [projectId] };
        var resolvedScope = await scope.ServiceProvider.GetRequiredService<IGovernanceProjectScopeResolver>()
            .ResolveAsync([projectId], CancellationToken.None);
        resolvedScope.Should().ContainSingle()
            .Which.CanWrite.Should().BeFalse();
        var runId = $"governance-read-only-run-{Guid.NewGuid():N}";
        var review = await scope.ServiceProvider.GetRequiredService<IKnowledgeReviewService>()
            .ReviewAsync(
                new KnowledgeReviewRequest([projectId], LimitPerSection: 200, GovernanceRunId: runId),
                CancellationToken.None);
        var request = new GovernanceBatchExecuteRequest(
            runId,
            [projectId],
            review.DurableMemoryCoverage!.SnapshotToken,
            AllowedActionTypes: [GovernanceBatchActionType.Quarantine],
            ExecutionMode: GovernanceBatchExecutionMode.Interactive);

        var action = () => scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>()
            .ExecuteAsync(request, CancellationToken.None);

        await action.Should().ThrowAsync<UnauthorizedAccessException>()
            .WithMessage("*durable project grant*");
        (await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id)).Status
            .Should().Be(MemoryStatus.Active);
        (await db.MemoryRetentionStates.AsNoTracking().CountAsync(x => x.ResourceId == memory.Id))
            .Should().Be(0);
    }

    [DockerRequiredFact]
    public async Task Scheduled_Lineage_Rejects_CrossMode_Pollution_And_Remains_Executable()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = ScheduledActor(user);
        var projectId = $"scheduled-lineage-race-{Guid.NewGuid():N}";
        var memory = CreateRetentionCandidate(user, projectId);
        db.MemoryItems.Add(memory);
        await db.SaveChangesAsync();

        var runId = $"scheduled-lineage-race-{Guid.NewGuid():N}";
        var review = await scope.ServiceProvider.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
            ScheduledReviewRequest(projectId, runId),
            CancellationToken.None);
        await RecordReversibleDecisionAsync(scope.ServiceProvider, review);
        var scheduledRequest = ScheduledRequest(
            runId,
            projectId,
            review.DurableMemoryCoverage!.SnapshotToken,
            [GovernanceBatchActionType.Quarantine]);
        var receipts = scope.ServiceProvider.GetRequiredService<IGovernanceRunReceiptService>();
        var eventCountBefore = await db.GovernanceRunReceipts.AsNoTracking()
            .CountAsync(x => x.GovernanceRunId == runId);
        var pollution = () => receipts.RecordExecutionStartedAsync(
            scheduledRequest with
            {
                ExecutionMode = GovernanceBatchExecutionMode.Interactive,
                ReceiptContractIdentity = null
            },
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        await pollution.Should().ThrowAsync<GovernanceBatchException>()
            .Where(x => x.Code == GovernanceBatchErrorCode.SchemaCapabilityMismatch);
        (await db.GovernanceRunReceipts.AsNoTracking().CountAsync(x => x.GovernanceRunId == runId))
            .Should().Be(eventCountBefore, "a cross-mode event cannot pollute a scheduled lineage");

        var result = await scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>()
            .ExecuteAsync(scheduledRequest, CancellationToken.None);

        result.ErrorCode.Should().Be(GovernanceBatchErrorCode.None);
        result.AppliedCount.Should().Be(1);
        (await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id)).Status
            .Should().Be(MemoryStatus.Archived);
    }

    [DockerRequiredFact]
    public async Task Run_Lock_Serializes_Concurrent_Receipt_Writes()
    {
        using var lockScope = environment.GetFactory().Services.CreateScope();
        using var writerScope = environment.GetFactory().Services.CreateScope();
        var lockDb = lockScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await lockDb.TenantUsers.AsNoTracking()
            .SingleAsync(x => x.Username == "contract-test-admin");
        lockScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = ScheduledActor(user);
        var runId = $"scheduled-lineage-lock-{Guid.NewGuid():N}";
        var writerDb = writerScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        await writerDb.Database.OpenConnectionAsync(CancellationToken.None);
        var productionLock = await lockScope.ServiceProvider
            .GetRequiredService<IGovernanceRunReceiptService>()
            .AcquireRunLockAsync(runId, CancellationToken.None);
        await using var runLock = await PostgresAdvisoryLockBarrier.CreateAsync(
            productionLock,
            lockDb.Database.GetDbConnection(),
            writerDb.Database.GetDbConnection(),
            environment.PostgresConnectionString!);

        var writer = Task.Run(async () =>
        {
            writerScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = ScheduledActor(user);
            await writerScope.ServiceProvider.GetRequiredService<IGovernanceRunReceiptService>()
                .RecordReviewStartedAsync(
                    runId,
                    DateTimeOffset.UtcNow,
                    CurrentScheduledReceiptIdentity(),
                    CancellationToken.None);
        });

        await runLock.WaitForWriterBlockedAsync();

        await runLock.ReleaseHolderAsync();
        await writer.WaitAsync(TimeSpan.FromSeconds(10));
        (await lockDb.GovernanceRunReceipts.AsNoTracking().CountAsync(x => x.GovernanceRunId == runId))
            .Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Cancelled_same_run_waiter_can_resume_while_other_runs_have_independent_admission()
    {
        var factory = environment.GetFactory();
        using var holderScope = factory.Services.CreateScope();
        using var waiterScope = factory.Services.CreateScope();
        using var otherScope = factory.Services.CreateScope();
        var holderDb = holderScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var waiterDb = waiterScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await holderDb.TenantUsers.AsNoTracking().SingleAsync(row => row.Username == "contract-test-admin");
        var projectId = $"scheduled-admission-{Guid.NewGuid():N}";
        holderDb.MemoryItems.Add(CreateRetentionCandidate(user, projectId));
        await holderDb.SaveChangesAsync();
        var actor = ScheduledActor(user);
        holderScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = actor;
        waiterScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = actor;
        otherScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = actor;
        var heldRunId = $"scheduled-held-{Guid.NewGuid():N}";
        var otherRunId = $"scheduled-other-{Guid.NewGuid():N}";
        var receipts = holderScope.ServiceProvider.GetRequiredService<IGovernanceRunReceiptService>();
        var waiter = waiterScope.ServiceProvider.GetRequiredService<IScheduledGovernanceService>();
        var other = otherScope.ServiceProvider.GetRequiredService<IScheduledGovernanceService>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await waiterDb.Database.OpenConnectionAsync(deadline.Token);
        var holder = await receipts.AcquireRunLockAsync(heldRunId, deadline.Token);
        await using var barrier = await PostgresAdvisoryLockBarrier.CreateAsync(holder,
            holderDb.Database.GetDbConnection(), waiterDb.Database.GetDbConnection(), environment.PostgresConnectionString!, deadline.Token);
        await receipts.RecordReviewStartedAsync(heldRunId, DateTimeOffset.UtcNow, CurrentScheduledReceiptIdentity(), deadline.Token);

        using var waiterCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var waiting = waiter.ReviewAsync(new(heldRunId), waiterCancellation.Token);
        try
        {
            await barrier.WaitForWriterBlockedAsync(deadline.Token);
            var independent = await other.ReviewAsync(new(otherRunId), deadline.Token);
            independent.ResolvedProjectIds.Should().Contain(projectId);
            var independentReceipt = await other.GetReceiptAsync(otherRunId, deadline.Token, includeReliabilityHistory: false);
            independentReceipt.GovernanceRunId.Should().Be(otherRunId);
            independentReceipt.Status.Should().Be("Completed");
            independentReceipt.FinalSnapshotToken.Should().Be(independent.SnapshotToken);
            (await receipts.GetAsync(heldRunId, deadline.Token))!.Status.Should().Be("Running");
        }
        finally
        {
            await waiterCancellation.CancelAsync();
            await FluentActions.Awaiting(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)))
                .Should().ThrowAsync<OperationCanceledException>();
        }

        (await holderDb.GovernanceRunReceipts.AsNoTracking().CountAsync(row => row.GovernanceRunId == heldRunId))
            .Should().Be(1, "the cancelled waiter must not append a receipt");
        await barrier.ReleaseHolderAsync(deadline.Token);
        var resumed = await waiter.ReviewAsync(new(heldRunId), deadline.Token);
        resumed.ResolvedProjectIds.Should().Contain(projectId);
        var resumedReceipt = await waiter.GetReceiptAsync(heldRunId, deadline.Token, includeReliabilityHistory: false);
        resumedReceipt.GovernanceRunId.Should().Be(heldRunId);
        resumedReceipt.Terminal.Should().BeTrue();
        resumedReceipt.Status.Should().Be("Completed");
        resumedReceipt.FinalSnapshotToken.Should().Be(resumed.SnapshotToken);
    }

    [DockerRequiredFact]
    public async Task Interactive_Executor_Must_Not_Broaden_Exact_Insight_Whitespace_Matching()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = GenericAdminActor(user);
        var suffix = Guid.NewGuid().ToString("N");
        var projectId = $"insight-exact-whitespace-{suffix}";
        var runId = $"insight-exact-whitespace-run-{suffix}";
        var now = DateTimeOffset.UtcNow;
        var session = new ConversationSession
        {
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ConversationId = $"insight-exact-whitespace-{suffix}",
            ProjectId = projectId,
            ProjectName = projectId,
            SourceSystem = "integration-test",
            LastTurnId = "turn-1",
            StartedAt = now,
            LastCheckpointAt = now,
            UpdatedAt = now
        };
        var checkpoint = new ConversationCheckpoint
        {
            Session = session,
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ConversationId = session.ConversationId,
            TurnId = "turn-1",
            ProjectId = projectId,
            ProjectName = projectId,
            SourceSystem = session.SourceSystem,
            SourceRef = "integration://exact-whitespace",
            DedupKey = $"exact-whitespace:{suffix}",
            CreatedAt = now
        };
        var insight = new ConversationInsight
        {
            Session = session,
            Checkpoint = checkpoint,
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ConversationId = session.ConversationId,
            TurnId = "turn-1",
            ProjectId = projectId,
            ProjectName = projectId,
            SourceSystem = session.SourceSystem,
            SourceRef = checkpoint.SourceRef,
            SourceKind = ConversationSourceKind.AgentSupplemental,
            InsightType = ConversationInsightType.Episode,
            Title = "Exact  whitespace evidence",
            Content = "The candidate must not match collapsed whitespace.",
            Summary = "Exact  whitespace summary",
            Importance = .5m,
            Confidence = .99m,
            DedupKey = $"exact-whitespace-insight:{suffix}",
            PromotionStatus = ConversationPromotionStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        var durable = new MemoryItem
        {
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ProjectId = projectId,
            ExternalKey = $"exact-whitespace-memory:{suffix}",
            Scope = MemoryScope.Project,
            MemoryType = MemoryType.Episode,
            Title = "Exact whitespace evidence",
            Content = insight.Content,
            Summary = "Exact whitespace summary",
            SourceType = "verified-test-evidence",
            SourceRef = "integration://exact-whitespace",
            Tags = ["synthetic-disposable"],
            Importance = .6m,
            Confidence = .99m,
            Status = MemoryStatus.Active,
            AuthorityState = MemoryAuthorityState.Current,
            ValidFrom = now,
            MetadataJson = "{}",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.AddRange(insight, durable);
        await db.SaveChangesAsync(CancellationToken.None);
        var review = await scope.ServiceProvider.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
            new KnowledgeReviewRequest([projectId], LimitPerSection: 200, GovernanceRunId: runId),
            CancellationToken.None);
        var request = new GovernanceBatchExecuteRequest(
            runId,
            [projectId],
            review.DurableMemoryCoverage!.SnapshotToken,
            AllowedActionTypes: [GovernanceBatchActionType.ConversationInsightDisposition],
            ExecutionMode: GovernanceBatchExecutionMode.Interactive);

        var result = await scope.ServiceProvider.GetRequiredService<IGovernanceBatchExecutor>()
            .ExecuteAsync(request, CancellationToken.None);

        result.ErrorCode.Should().Be(GovernanceBatchErrorCode.None);
        result.SemanticAutoResolvedCount.Should().Be(0);
        (await db.ConversationInsights.AsNoTracking().SingleAsync(x => x.Id == insight.Id))
            .PromotionStatus.Should().Be(ConversationPromotionStatus.Deferred);
    }

    [DockerRequiredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scheduled_deferred_insight_skips_only_the_evidence_bound_to_its_read_only_plan(bool useResourceClaim)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var user = await CreateReviewGrantOwnerAsync(db);
        var projectId = $"scheduled-deferred-{Guid.NewGuid():N}";
        services.GetRequiredService<IRequestActorAccessor>().Current =
            ScheduledActor(user) with { AllowedProjectIds = [projectId] };

        var now = DateTimeOffset.UtcNow;
        var session = new ConversationSession
        {
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ProjectId = projectId,
            ProjectName = projectId,
            ConversationId = projectId,
            SourceSystem = "integration-test",
            LastTurnId = "turn-1",
            StartedAt = now,
            LastCheckpointAt = now,
            UpdatedAt = now
        };
        var checkpoint = new ConversationCheckpoint
        {
            Session = session,
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ConversationId = session.ConversationId,
            TurnId = session.LastTurnId,
            ProjectId = projectId,
            ProjectName = projectId,
            SourceSystem = session.SourceSystem,
            SourceRef = "integration://deferred",
            DedupKey = projectId,
            CreatedAt = now
        };
        var insight = new ConversationInsight
        {
            Session = session,
            Checkpoint = checkpoint,
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ConversationId = session.ConversationId,
            TurnId = session.LastTurnId,
            ProjectId = projectId,
            ProjectName = projectId,
            SourceSystem = session.SourceSystem,
            SourceRef = checkpoint.SourceRef,
            SourceKind = ConversationSourceKind.AgentSupplemental,
            InsightType = ConversationInsightType.Episode,
            Title = "Deferred insight with exact evidence",
            Content = "Synthetic proof for a deferred insight.",
            Summary = "Synthetic proof for a deferred insight.",
            Importance = .5m,
            Confidence = .99m,
            DedupKey = projectId,
            PromotionStatus = ConversationPromotionStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ConversationInsights.Add(insight);
        await db.SaveChangesAsync();
        var conversation = services.GetRequiredService<IConversationAutomationService>();
        await conversation.SetInsightDispositionAsync(
            new ConversationInsightDispositionRequest(insight.Id, ConversationInsightDisposition.Deferred, "Waiting for durable evidence."),
            CancellationToken.None);
        var before = await db.ConversationInsights.AsNoTracking().SingleAsync(x => x.Id == insight.Id);
        before.GovernanceEvidenceFingerprint.Should().NotBeNullOrWhiteSpace();

        var exact = CreateRetentionCandidate(user, projectId);
        exact.Title = insight.Title;
        exact.Content = insight.Content;
        exact.Summary = insight.Summary;
        exact.Importance = .5m;
        exact.Confidence = .99m;
        exact.AuthorityState = MemoryAuthorityState.Current;
        exact.ValidFrom = now;
        db.MemoryItems.Add(exact);
        await db.SaveChangesAsync();

        var knowledgeReview = services.GetRequiredService<IKnowledgeReviewService>();
        var oldRun = $"deferred-old-{Guid.NewGuid():N}";
        var review = await knowledgeReview.ReviewAsync(
            ScheduledReviewRequest(projectId, oldRun) with { ReadOnlyPlan = true }, CancellationToken.None);
        var candidate = review.GovernancePlan.Single(x => x.AuthorityResourceId == insight.Id);
        candidate.RelatedResourceIds.Should().Equal(exact.Id);
        candidate.SemanticEvidenceHash.Should().NotBeNullOrWhiteSpace();
        await RecordReversibleDecisionAsync(services, review);
        var afterReview = await db.ConversationInsights.AsNoTracking().SingleAsync(x => x.Id == insight.Id);
        afterReview.PromotionStatus.Should().Be(ConversationPromotionStatus.Deferred);
        afterReview.GovernanceRetryCount.Should().Be(before.GovernanceRetryCount);
        afterReview.UpdatedAt.Should().Be(before.UpdatedAt);
        afterReview.GovernanceEvidenceFingerprint.Should().Be(before.GovernanceEvidenceFingerprint);

        exact.MetadataJson = """{"review":"evidence changed after planning"}""";
        await db.SaveChangesAsync();
        var executor = services.GetRequiredService<IGovernanceBatchExecutor>();
        var staleBatch = await executor.ExecuteAsync(
            ScheduledRequest(oldRun, projectId, review.DurableMemoryCoverage!.SnapshotToken,
                [GovernanceBatchActionType.ConversationInsightDisposition]), CancellationToken.None);
        staleBatch.Items.Should().Contain(x => x.ResourceId == insight.Id &&
            x.Disposition == GovernanceBatchItemDisposition.RequiresUserDecision &&
            x.Summary.Contains("exact durable evidence changed", StringComparison.Ordinal));
        var stale = await conversation.SkipInsightWithEvidenceAsync(new(insight.Id, oldRun, "Stale plan proof."),
            new(exact.Id, projectId, before.UpdatedAt, .90m) { DeferredEvidenceHash = candidate.SemanticEvidenceHash },
            CancellationToken.None);
        stale.Should().Be(ConversationInsightSkipOutcome.EvidenceChanged);
        (await db.ConversationInsights.AsNoTracking().SingleAsync(x => x.Id == insight.Id))
            .PromotionStatus.Should().Be(ConversationPromotionStatus.Deferred);

        var newRun = $"deferred-current-{Guid.NewGuid():N}";
        var parallelPair = useResourceClaim ? await AddDeferredPairAsync("parallel") : default;
        var recoveryPair = useResourceClaim ? await AddDeferredPairAsync("recovery") : default;
        var driftPair = useResourceClaim ? await AddDeferredPairAsync("drift") : default;
        var fresh = await knowledgeReview.ReviewAsync(
            ScheduledReviewRequest(projectId, newRun) with { ReadOnlyPlan = true }, CancellationToken.None);
        await RecordReversibleDecisionAsync(services, fresh);
        if (useResourceClaim)
        {
            var reviewed = fresh.GovernancePlan.Single(item => item.AuthorityResourceId == insight.Id);
            var visibleState = fresh.GovernedExceptionStates.Single(state => state.Key == $"insight:{insight.Id:D}");
            visibleState.EvidenceFingerprint.Should().Be(reviewed.SemanticEvidenceHash);
            visibleState.ScheduledBindingFingerprint.Should().NotBeNullOrWhiteSpace();
            JsonSerializer.Serialize(visibleState).Should().NotContain("ScheduledBindingFingerprint");
            using var dispatchTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = dispatchTimeout.Token;
            var reviewBinding = CreateReviewBinding(services);
            var request = ReviewRequest(fresh);
            var reviewedDispatch = await reviewBinding.TryBindAsync(request, reviewed, ct);
            reviewedDispatch.Should().NotBeNull();
            var reviewedEvidence = reviewedDispatch!.Evidence;
            reviewedEvidence.InsightUpdatedAt.Should().Be(before.UpdatedAt);
            (await reviewBinding.TryBindAsync(request, reviewed with { SemanticEvidenceHash = new string('0', 64) }, ct))
                .Should().BeNull("an alternate fingerprint is not the saved review proof");
            (await reviewBinding.TryBindAsync(request, reviewed with { RelatedResourceIds = [Guid.NewGuid()] }, ct))
                .Should().BeNull("the saved proof also binds the related Memory identity");
            var unrelatedSnapshot = () => reviewBinding.TryBindAsync(request with { SnapshotToken = "wrong-snapshot" }, reviewed, ct);
            (await unrelatedSnapshot.Should().ThrowAsync<GovernanceBatchException>())
                .Which.Code.Should().Be(GovernanceBatchErrorCode.CursorSnapshotMismatch);
            var source = services.GetRequiredService<NpgsqlDataSource>();
            var claims = new ScheduledGovernanceResourceClaimStore(source);
            var owner = new ScheduledGovernanceClaimOwner(user.TenantId, user.Id, Guid.NewGuid(), newRun);
            var target = new ScheduledGovernanceClaimTarget(projectId, ScheduledGovernanceResourceKind.ConversationInsight, insight.Id);
            var authority = new ScheduledGovernanceClaimTarget(projectId, ScheduledGovernanceResourceKind.MemoryItem, exact.Id);
            var effect = new ScheduledGovernanceInsightEffect(projectId, insight.Id, exact.Id, before.UpdatedAt, reviewedDispatch.RequestHash);
            var time = DateTimeOffset.UtcNow;
            var duration = ScheduledGovernanceResourceClaimStore.DefaultLeaseDuration;
            var reader = new ScheduledGovernanceClaimedInsightReader(db, services.GetRequiredService<IRequestActorAccessor>(),
                conversation, claims, TimeProvider.System);
            await AssertInsightClaimRevocationAsync(services, user, insight, reader, claims, time, ct);
            var firstRead = await reader.TryReadAsync(projectId, insight.Id, owner.WorkerId, newRun, time.AddMinutes(10),
                time.AddMinutes(2), CancellationToken.None);
            firstRead.Should().NotBeNull();
            firstRead!.Insight.UpdatedAt.Should().Be(before.UpdatedAt);
            var competingRead = await reader.TryReadAsync(projectId, insight.Id, Guid.NewGuid(), $"other-{newRun}", time.AddMinutes(10),
                time.AddMinutes(2), CancellationToken.None);
            competingRead.Should().BeNull();
            var incomplete = firstRead.Lease;
            var missingAuthority = new ScheduledGovernanceClaimedInsightCommit(db, claims, owner, effect, incomplete);
            var input = new ConversationInsightGovernanceRequest(insight.Id, newRun, "Exact authorized claim.");
            (await conversation.SkipClaimedInsightWithEvidenceAsync(input, reviewedEvidence, missingAuthority, CancellationToken.None))
                .Should().Be(ConversationInsightSkipOutcome.ClaimUnavailable);
            missingAuthority.Receipt.Should().BeNull();
            (await db.ConversationInsights.AsNoTracking().SingleAsync(row => row.Id == insight.Id))
                .PromotionStatus.Should().Be(ConversationPromotionStatus.Deferred);
            (await claims.TryReleaseAsync(incomplete, CancellationToken.None)).Should().BeTrue();

            var excess = authority with { ResourceId = Guid.NewGuid() };
            var extraLease = await claims.TryAcquireAsync(owner, [target, authority, excess], time.AddMinutes(10),
                time.AddMinutes(2), duration, CancellationToken.None);
            extraLease.Should().NotBeNull();
            var tooManyResources = new ScheduledGovernanceClaimedInsightCommit(db, claims, owner, effect, extraLease);
            (await conversation.SkipClaimedInsightWithEvidenceAsync(input, reviewedEvidence, tooManyResources, CancellationToken.None))
                .Should().Be(ConversationInsightSkipOutcome.ClaimUnavailable);
            (await claims.TryReleaseAsync(extraLease!, CancellationToken.None)).Should().BeTrue();

            var claimed = await reader.TryReadAsync(projectId, insight.Id, owner.WorkerId, newRun, time.AddMinutes(10),
                time.AddMinutes(2), CancellationToken.None);
            claimed.Should().NotBeNull();
            var actorAccessor = services.GetRequiredService<IRequestActorAccessor>();
            var originalActor = actorAccessor.Current;
            try
            {
                actorAccessor.Current = originalActor with { UserId = Guid.NewGuid() };
                (await reader.PrepareForWriteAsync(claimed!, time.AddMinutes(10),
                    (_, _) => throw new InvalidOperationException("A different actor must not receive a claimed Insight."),
                    CancellationToken.None)).Should().BeNull();
            }
            finally
            {
                actorAccessor.Current = originalActor;
            }
            (await claims.TryReleaseAsync(claimed!.Lease, CancellationToken.None)).Should().BeTrue();

            var actor = actorAccessor.Current;
            var dispatcher = new ScheduledGovernanceClaimedInsightDispatch(db, actorAccessor, conversation, claims, reader,
                services.GetRequiredService<IGovernanceRunReceiptService>(), services.GetRequiredService<IConversationAdjudicationService>());
            var staleReview = await ReviewedAsync(reviewBinding, driftPair, fresh);
            var revisedAt = staleReview.Evidence.InsightUpdatedAt.AddMilliseconds(1);
            (await db.ConversationInsights.Where(row => row.Id == driftPair.InsightId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.UpdatedAt, revisedAt), ct)).Should().Be(1);
            var previousItem = fresh.GovernancePlan.Single(item => item.AuthorityResourceId == driftPair.InsightId);
            var altered = await reviewBinding.TryBindAsync(request, previousItem with
            {
                ItemKey = FormattableString.Invariant($"insight:{driftPair.InsightId:N}:{revisedAt.UtcTicks}")
            }, ct);
            altered.Should().BeNull("the saved proof binds the exact reviewed source version");
            await using var nextScope = environment.GetFactory().Services.CreateAsyncScope();
            var nextServices = nextScope.ServiceProvider;
            var nextDb = nextServices.GetRequiredService<MemoryDbContext>();
            var nextActor = nextServices.GetRequiredService<IRequestActorAccessor>();
            nextActor.Current = actor;
            var nextClaims = new ScheduledGovernanceResourceClaimStore(nextServices.GetRequiredService<NpgsqlDataSource>());
            var nextConversation = nextServices.GetRequiredService<IConversationAutomationService>();
            var nextReader = new ScheduledGovernanceClaimedInsightReader(nextDb, nextActor,
                nextConversation, nextClaims, TimeProvider.System);
            var nextDispatcher = new ScheduledGovernanceClaimedInsightDispatch(
                nextDb, nextActor, nextConversation, nextClaims, nextReader,
                nextServices.GetRequiredService<IGovernanceRunReceiptService>(), nextServices.GetRequiredService<IConversationAdjudicationService>());
            var nextWorker = Guid.NewGuid();
            var nextRun = $"next-{newRun}";
            var nextPlan = await nextServices.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
                ScheduledReviewRequest(projectId, nextRun) with { ReadOnlyPlan = true }, ct);
            await RecordReversibleDecisionAsync(nextServices, nextPlan);
            var nextBinding = CreateReviewBinding(nextServices);
            var nextReview = await ReviewedAsync(nextBinding, (insight.Id, exact.Id), nextPlan);
            var boundedRequest = ReviewRequest(nextPlan) with { MaxMutations = 1 };
            var parallelReview = await ReviewedAsync(nextBinding, parallelPair, nextPlan, boundedRequest);
            var abandonedReview = await ReviewedAsync(reviewBinding, recoveryPair, fresh);

            var started = await ReadDatabaseTimeAsync();
            var boundary = started.AddSeconds(15);
            var window = new ScheduledGovernanceDispatchWindow(boundary.AddMinutes(-10), started.AddMinutes(2));
            var nextWindow = new ScheduledGovernanceDispatchWindow(boundary, started.AddMinutes(3));
            var abandonment = window with { CompletionDeadline = boundary.AddSeconds(4) };
            (await dispatcher.TryPrepareAsync(staleReview, window, owner.WorkerId, UnexpectedRead, ct))
                .Should().BeNull("the previously reviewed version no longer matches");
            var pendingStaleBatch = await new ScheduledGovernanceClaimedInsightBatch(reviewBinding, dispatcher)
                .ExecuteAsync(request, [previousItem], window, owner.WorkerId, ct);
            pendingStaleBatch.Should().ContainSingle().Which.Should().Be(
                new ScheduledGovernanceInsightBatchItem(previousItem.ItemKey, ScheduledGovernanceInsightBatchDisposition.Pending, null));
            (await dispatcher.FindReceiptAsync(staleReview, owner.WorkerId, ct)).Should().BeNull();
            var prepared = await dispatcher.TryPrepareAsync(reviewedDispatch, window, owner.WorkerId,
                (_, token) => RevalidateAsync(db, actor, reviewedDispatch, token), ct);
            prepared.Should().NotBeNull();
            var abandoned = await dispatcher.TryPrepareAsync(abandonedReview, abandonment, owner.WorkerId,
                (_, token) => RevalidateAsync(db, actor, abandonedReview, token), ct);
            abandoned.Should().NotBeNull();
            (await nextDispatcher.TryPrepareAsync(parallelReview, nextWindow, nextWorker, UnexpectedRead, ct))
                .Should().BeNull("the next slot cannot claim a real Insight early");
            await WaitForDatabaseTimeAsync(boundary);
            (await nextDispatcher.TryPrepareAsync(nextReview, nextWindow, nextWorker, UnexpectedRead, ct)).Should().BeNull();
            var batchItems = new[] { PlanItem(nextPlan, insight.Id), PlanItem(nextPlan, parallelPair.InsightId),
                PlanItem(nextPlan, driftPair.InsightId) };
            var nextBatch = new ScheduledGovernanceClaimedInsightBatch(nextBinding, nextDispatcher);
            var partial = await nextBatch.ExecuteAsync(boundedRequest, batchItems, nextWindow, nextWorker, ct);
            partial.Select(item => item.Disposition).Should().Equal(
                ScheduledGovernanceInsightBatchDisposition.Pending, ScheduledGovernanceInsightBatchDisposition.Applied,
                ScheduledGovernanceInsightBatchDisposition.Pending);
            var parallelResult = partial[1];
            parallelResult.Receipt.Should().NotBeNull();
            partial[0].Receipt.Should().BeNull();
            partial[2].Receipt.Should().BeNull();
            var changedPayload = () => nextBatch.ExecuteAsync(ReviewRequest(nextPlan), batchItems, nextWindow, nextWorker, ct);
            (await changedPayload.Should().ThrowAsync<GovernanceBatchException>())
                .Which.Code.Should().Be(GovernanceBatchErrorCode.ReplayPayloadMismatch);

            await using var restartScope = environment.GetFactory().Services.CreateAsyncScope();
            var restarted = restartScope.ServiceProvider;
            var restartDb = restarted.GetRequiredService<MemoryDbContext>();
            var restartActor = restarted.GetRequiredService<IRequestActorAccessor>();
            restartActor.Current = actor;
            var restartClaims = new ScheduledGovernanceResourceClaimStore(restarted.GetRequiredService<NpgsqlDataSource>());
            var restartConversation = restarted.GetRequiredService<IConversationAutomationService>();
            var restartReader = new ScheduledGovernanceClaimedInsightReader(
                restartDb, restartActor, restartConversation, restartClaims, TimeProvider.System);
            var restartDispatcher = new ScheduledGovernanceClaimedInsightDispatch(restartDb, restartActor,
                restartConversation, restartClaims, restartReader, restarted.GetRequiredService<IGovernanceRunReceiptService>(),
                restarted.GetRequiredService<IConversationAdjudicationService>());
            var restartBinding = CreateReviewBinding(restarted);
            var restartBatch = new ScheduledGovernanceClaimedInsightBatch(restartBinding, restartDispatcher);
            var registered = await restartDispatcher.ReadPendingInsightsAsync(projectId, ct);
            registered.Select(item => item.InsightId).Should().BeEquivalentTo(new[] { insight.Id, driftPair.InsightId });
            registered.Single(item => item.InsightId == driftPair.InsightId).ReviewedUpdatedAt.Should().Be(revisedAt);
            restartActor.Current = actor with { UserId = Guid.NewGuid() };
            try
            {
                (await restartDispatcher.ReadPendingInsightsAsync(projectId, ct)).Should().BeEmpty("the pending source belongs to the original owner");
            }
            finally
            {
                restartActor.Current = actor;
            }

            var retried = await restartBatch.ExecuteAsync(boundedRequest, batchItems, nextWindow, Guid.NewGuid(), ct);
            retried.Select(item => item.Disposition).Should().Equal(
                ScheduledGovernanceInsightBatchDisposition.Pending, ScheduledGovernanceInsightBatchDisposition.Replayed,
                ScheduledGovernanceInsightBatchDisposition.Pending);
            retried[1].Receipt.Should().Be(parallelResult.Receipt);
            retried[2].Receipt.Should().BeNull("restarting the Worker cannot restart the original request's write budget");

            var temporarilyBlocked = await ReadDatabaseTimeAsync();
            (await nextDb.ConversationInsights.Where(row => row.Id == driftPair.InsightId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.GovernanceBlockedAt, temporarilyBlocked), ct)).Should().Be(1);
            var duringBlock = await restarted.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
                ScheduledReviewRequest(projectId, $"blocked-{newRun}") with { ReadOnlyPlan = true }, ct);
            duringBlock.GovernancePlan.Should().NotContain(item => item.AuthorityResourceId == driftPair.InsightId);
            (await restartDispatcher.ReadPendingInsightsAsync(projectId, ct)).Should().Contain(
                new ScheduledGovernancePendingInsight(driftPair.InsightId, revisedAt));
            (await nextDb.ConversationInsights.Where(row => row.Id == driftPair.InsightId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.GovernanceBlockedAt, (DateTimeOffset?)null), ct)).Should().Be(1);

            var restartedPlan = await restarted.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
                ScheduledReviewRequest(projectId, $"resume-{newRun}") with { ReadOnlyPlan = true }, ct);
            restartedPlan.GovernancePlan.Should().Contain(item => item.AuthorityResourceId == insight.Id);
            restartedPlan.GovernancePlan.Should().Contain(item => item.AuthorityResourceId == driftPair.InsightId);
            restartedPlan.GovernancePlan.Should().NotContain(item => item.AuthorityResourceId == parallelPair.InsightId);
            await RecordReversibleDecisionAsync(restarted, restartedPlan);
            var takeoverReview = await ReviewedAsync(restartBinding, recoveryPair, restartedPlan);
            var revisedReview = await ReviewedAsync(restartBinding, driftPair, restartedPlan);
            revisedReview.Evidence.InsightUpdatedAt.Should().Be(revisedAt);
            revisedReview.Evidence.DeferredEvidenceHash.Should().NotBe(staleReview.Evidence.DeferredEvidenceHash);
            var revised = await nextDispatcher.TryPrepareAsync(revisedReview, nextWindow, nextWorker,
                (_, token) => RevalidateAsync(nextDb, actor, revisedReview, token), ct);
            revised.Should().NotBeNull();
            var deniedGrant = new TenantProjectGrant { TenantId = user.TenantId, ProjectId = projectId, CanWrite = false };
            nextDb.TenantProjectGrants.Add(deniedGrant);
            await nextDb.SaveChangesAsync(ct);
            var commitAfterRevocation = () => nextDispatcher.CompleteAsync(revised!, ct);
            await commitAfterRevocation.Should().ThrowAsync<UnauthorizedAccessException>();
            var prepareAfterRevocation = () => nextDispatcher.TryPrepareAsync(revisedReview, nextWindow, nextWorker, UnexpectedRead, ct);
            await prepareAfterRevocation.Should().ThrowAsync<UnauthorizedAccessException>();
            (await restartDispatcher.ReadPendingInsightsAsync(projectId, ct)).Should().Contain(
                new ScheduledGovernancePendingInsight(driftPair.InsightId, revisedAt));
            // The failed commit rolls back and clears its DbContext's tracked entities.
            (await nextDb.TenantProjectGrants.Where(grant => grant.Id == deniedGrant.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(grant => grant.CanRead, false), ct)).Should().Be(1);
            var readAfterRevocation = () => restartDispatcher.ReadPendingInsightsAsync(projectId, ct);
            await readAfterRevocation.Should().ThrowAsync<UnauthorizedAccessException>();
            (await nextDb.TenantProjectGrants.Where(grant => grant.Id == deniedGrant.Id)
                .ExecuteDeleteAsync(ct)).Should().Be(1);
            (await dispatcher.FindReceiptAsync(revisedReview, owner.WorkerId, ct)).Should().BeNull();
            var restored = await nextDispatcher.TryPrepareAsync(revisedReview, nextWindow, nextWorker,
                (_, token) => RevalidateAsync(nextDb, actor, revisedReview, token), ct);
            restored.Should().NotBeNull();
            var revisedResult = await nextDispatcher.CompleteAsync(restored!, ct);
            revisedResult.Outcome.Should().Be(ConversationInsightSkipOutcome.Applied);
            revisedResult.Receipt.Should().NotBeNull();
            (await dispatcher.FindReceiptAsync(staleReview, owner.WorkerId, ct)).Should().BeNull();
            (await dispatcher.FindReceiptAsync(revisedReview, owner.WorkerId, ct)).Should().Be(revisedResult.Receipt);
            (await dispatcher.FindReceiptAsync(reviewedDispatch, owner.WorkerId, ct)).Should().BeNull();
            (await dispatcher.FindReceiptAsync(abandonedReview, owner.WorkerId, ct)).Should().BeNull();

            // Leave the first worker's complete claim in the database, as if the process disappeared.
            // A separate worker may take over only after PostgreSQL has reached its deadline.
            await WaitForDatabaseTimeAsync(abandonment.CompletionDeadline);
            var takeover = await nextDispatcher.TryPrepareAsync(takeoverReview, nextWindow, nextWorker,
                (_, token) => RevalidateAsync(nextDb, actor, takeoverReview, token), ct);
            takeover.Should().NotBeNull();
            var expiredAttempt = await dispatcher.CompleteAsync(abandoned!, ct);
            expiredAttempt.Outcome.Should().Be(ConversationInsightSkipOutcome.ClaimUnavailable);
            expiredAttempt.Receipt.Should().BeNull();
            var takeoverResult = await nextDispatcher.CompleteAsync(takeover!, ct);
            takeoverResult.Outcome.Should().Be(ConversationInsightSkipOutcome.Applied);
            takeoverResult.Receipt.Should().NotBeNull();
            (await dispatcher.FindReceiptAsync(abandonedReview, owner.WorkerId, ct)).Should().BeNull();
            (await dispatcher.FindReceiptAsync(takeoverReview, owner.WorkerId, ct)).Should().Be(takeoverResult.Receipt);
            (await dispatcher.FindReceiptAsync(parallelReview, owner.WorkerId, ct)).Should().Be(parallelResult.Receipt);

            var commit = new ScheduledGovernanceClaimedInsightCommit(db, claims, owner, effect, prepared!.Prepared.Lease);
            var otherRun = input with { GovernanceRunId = $"different-{newRun}" };
            (await conversation.SkipClaimedInsightWithEvidenceAsync(otherRun, reviewedEvidence, commit, CancellationToken.None))
                .Should().Be(ConversationInsightSkipOutcome.ClaimUnavailable);
            commit.Receipt.Should().BeNull();
            var result = await dispatcher.CompleteAsync(prepared, ct);
            result.Outcome.Should().Be(ConversationInsightSkipOutcome.Applied);
            result.Receipt.Should().NotBeNull();
            result.Receipt!.Outcome.Should().Be(ScheduledGovernanceClaimOutcome.Applied);
            result.Receipt.CompletedAt.Should().BeOnOrAfter(window.NextTriggerAt);
            (await nextDispatcher.FindReceiptAsync(reviewedDispatch, nextWorker, ct)).Should().Be(result.Receipt);
            (await nextDispatcher.FindReceiptAsync(nextReview, nextWorker, ct)).Should().BeNull();
            var recovery = new ScheduledGovernanceClaimedInsightCommit(db, claims, owner with { WorkerId = Guid.NewGuid() }, effect);
            (await conversation.SkipClaimedInsightWithEvidenceAsync(input, reviewedEvidence, recovery, CancellationToken.None))
                .Should().Be(ConversationInsightSkipOutcome.Replayed);
            recovery.Receipt.Should().Be(result.Receipt);
            (await conversation.SkipClaimedInsightWithEvidenceAsync(otherRun, reviewedEvidence, recovery, CancellationToken.None))
                .Should().Be(ConversationInsightSkipOutcome.AlreadyTerminal);
            recovery.Receipt.Should().BeNull();
            var differentRequest = new ScheduledGovernanceClaimedInsightCommit(db, claims, owner,
                effect with { RequestHash = new string('d', 64) });
            (await conversation.SkipClaimedInsightWithEvidenceAsync(input, reviewedEvidence, differentRequest, CancellationToken.None))
                .Should().Be(ConversationInsightSkipOutcome.AlreadyTerminal);
            differentRequest.Receipt.Should().BeNull();

            (await restartDispatcher.ReadPendingInsightsAsync(projectId, ct)).Should().BeEmpty();
            var reconciled = await restartBatch.ExecuteAsync(boundedRequest, batchItems, nextWindow, Guid.NewGuid(), ct);
            reconciled.Select(item => item.Disposition).Should().Equal(
                ScheduledGovernanceInsightBatchDisposition.AlreadyApplied, ScheduledGovernanceInsightBatchDisposition.Replayed,
                ScheduledGovernanceInsightBatchDisposition.AlreadyApplied);
            reconciled[0].Receipt.Should().BeNull("another run's exact applied version must not reveal its receipt");
            reconciled[1].Receipt.Should().Be(parallelResult.Receipt);
            reconciled[2].Receipt.Should().BeNull("another run applied the re-reviewed version");
            var oldVersion = await new ScheduledGovernanceClaimedInsightBatch(reviewBinding, dispatcher)
                .ExecuteAsync(request, [previousItem], nextWindow, Guid.NewGuid(), ct);
            oldVersion.Should().ContainSingle().Which.Should().Be(
                new ScheduledGovernanceInsightBatchItem(previousItem.ItemKey, ScheduledGovernanceInsightBatchDisposition.Pending, null),
                "a receipt for a newer source version must not settle the old review");
            (await restartDispatcher.ReadPendingInsightsAsync(projectId, ct)).Should().BeEmpty(
                "late admission of previously reviewed metadata cannot recreate a settled entry");
            await nextDb.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO authority.scheduled_governance_pending_insights
                    (tenant_id, owner_user_id, project_key, insight_id, source_version)
                VALUES ({user.TenantId}, {user.Id}, {ProjectContext.IdentityKey(projectId)}, {driftPair.InsightId}, {revisedAt.UtcTicks})
                """, ct);
            (await restartDispatcher.ReadPendingInsightsAsync(projectId, ct)).Should().BeEmpty(
                "a late enrollment invisible to the writer's snapshot must yield to the exact applied receipt");

            var audits = await nextDb.SecurityAuditEvents.AsNoTracking()
                .Where(row => row.TenantId == user.TenantId && row.ActorUserId == user.Id &&
                    row.EventType == SecurityAuditEventType.ConversationInsightGovernanceUpdated && row.Outcome == "Skipped")
                .Select(row => row.DetailsJson).ToListAsync(ct);
            foreach (var accepted in new[] { reviewedDispatch, parallelReview, takeoverReview, revisedReview })
            {
                var updated = await nextDb.ConversationInsights.AsNoTracking().SingleAsync(row => row.Id == accepted.InsightId, ct);
                updated.PromotionStatus.Should().Be(ConversationPromotionStatus.Skipped);
                updated.GovernanceRunId.Should().Be(accepted.RunId);
                var audit = audits.Should().ContainSingle(details => details.Contains(accepted.InsightId.ToString("D"))).Which;
                using var parsed = JsonDocument.Parse(audit);
                parsed.RootElement.GetProperty("governanceRunId").GetString().Should().Be(accepted.RunId);
            }

            var manualPair = await AddDeferredPairAsync("manual-closure");
            var manualRun = $"manual-closure-{newRun}";
            var manualPlan = await nextServices.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
                ScheduledReviewRequest(projectId, manualRun) with { ReadOnlyPlan = true }, ct);
            await RecordReversibleDecisionAsync(nextServices, manualPlan);
            var manualItem = PlanItem(manualPlan, manualPair.InsightId);
            var manualRequest = ReviewRequest(manualPlan);
            var manualReview = await ReviewedAsync(nextBinding, manualPair, manualPlan, manualRequest);
            await nextDispatcher.StageReviewedBatchAsync([manualReview], ct);
            (await nextDispatcher.ReadPendingInsightsAsync(projectId, ct)).Should().Contain(
                new ScheduledGovernancePendingInsight(manualPair.InsightId, manualReview.Evidence.InsightUpdatedAt));

            nextActor.Current = actor with { Scopes = [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite] };
            try
            {
                var manualService = nextServices.GetRequiredService<IConversationAdjudicationService>();
                var manualCandidate = (await manualService.PreviewAsync(new(projectId), ct)).Items
                    .Single(item => item.InsightId == manualPair.InsightId);
                await manualService.AdjudicateAsync(new(projectId, manualPair.InsightId, Guid.NewGuid(),
                    ConversationAdjudicationAction.ResolveSkipped, manualCandidate.EvidenceToken,
                    "Reviewed by the fixture owner.", "fixture-manual-closure"), ct);
            }
            finally
            {
                nextActor.Current = actor;
            }

            var matched = await nextBatch.ExecuteAsync(manualRequest, [manualItem], nextWindow, nextWorker, ct);
            matched.Should().ContainSingle().Which.Should().Be(
                new ScheduledGovernanceInsightBatchItem(manualItem.ItemKey, ScheduledGovernanceInsightBatchDisposition.NoChange, null));
            (await nextDispatcher.FindReceiptAsync(manualReview, nextWorker, ct)).Should().BeNull(
                "verifying the manual close does not create a scheduled mutation receipt");
            var replacedEvidence = manualItem with { RelatedResourceIds = [Guid.NewGuid()] };
            (await nextBatch.ExecuteAsync(manualRequest, [replacedEvidence], nextWindow, nextWorker, ct))
                .Should().ContainSingle().Which.Disposition.Should().Be(ScheduledGovernanceInsightBatchDisposition.Pending);

            var supersededPair = await AddDeferredPairAsync("superseded-decision");
            var supersededRun = $"superseded-{newRun}";
            var supersededPlan = await knowledgeReview.ReviewAsync(
                ScheduledReviewRequest(projectId, supersededRun) with { ReadOnlyPlan = true }, ct);
            await RecordReversibleDecisionAsync(services, supersededPlan);
            var superseded = await ReviewedAsync(reviewBinding, supersededPair, supersededPlan);
            await dispatcher.StageReviewedBatchAsync([superseded], ct);

            var nextReceipts = nextServices.GetRequiredService<IGovernanceRunReceiptService>();
            await using (await nextReceipts.AcquireRunLockAsync(supersededRun, ct))
            {
                await nextReceipts.RecordReviewStartedAsync(supersededRun, DateTimeOffset.UtcNow,
                    CurrentScheduledReceiptIdentity(), ct, isReReview: true);
            }

            var latest = await ReadDatabaseTimeAsync();
            var supersededWindow = new ScheduledGovernanceDispatchWindow(latest, latest.AddMinutes(2));
            var dispatchSuperseded = () => dispatcher.TryPrepareAsync(superseded, supersededWindow,
                owner.WorkerId, UnexpectedRead, ct);
            (await dispatchSuperseded.Should().ThrowAsync<GovernanceBatchException>())
                .Which.Code.Should().Be(GovernanceBatchErrorCode.ReReviewRequired);
            (await db.Database.SqlQuery<long>($"""
                SELECT COUNT(*) AS "Value"
                FROM authority.scheduled_governance_resource_claims
                WHERE tenant_id = {user.TenantId} AND resource_id = {supersededPair.InsightId}
                """).SingleAsync(ct)).Should().Be(0, "the current decision must be verified before claiming or reading the Insight");

            await AssertSourceChangesAfterPreparationAsync();

            async Task AssertSourceChangesAfterPreparationAsync()
            {
                var pair = await AddDeferredPairAsync("source-changes-after-preparation");
                var auditBinding = JsonSerializer.Serialize(new { insightId = pair.InsightId });
                var oldPlan = await knowledgeReview.ReviewAsync(
                    ScheduledReviewRequest(projectId, $"before-handoff-{newRun}") with { ReadOnlyPlan = true }, ct);
                await RecordReversibleDecisionAsync(services, oldPlan);
                var older = await ReviewedAsync(reviewBinding, pair, oldPlan);
                await dispatcher.StageReviewedBatchAsync([older], ct);

                var startedAt = await ReadDatabaseTimeAsync();
                var handoffWindow = new ScheduledGovernanceDispatchWindow(startedAt, startedAt.AddMinutes(2));
                var preparedOlder = await dispatcher.TryPrepareAsync(older, handoffWindow, owner.WorkerId,
                    (_, token) => RevalidateAsync(db, actor, older, token), ct);
                preparedOlder.Should().NotBeNull();

                var newVersion = older.Evidence.InsightUpdatedAt.AddMilliseconds(1);
                (await nextDb.ConversationInsights.Where(row => row.Id == pair.InsightId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.UpdatedAt, newVersion), ct)).Should().Be(1);
                var newPlan = await nextServices.GetRequiredService<IKnowledgeReviewService>().ReviewAsync(
                    ScheduledReviewRequest(projectId, $"after-handoff-{newRun}") with { ReadOnlyPlan = true }, ct);
                await RecordReversibleDecisionAsync(nextServices, newPlan);
                var newerRequest = ReviewRequest(newPlan);
                var newer = await ReviewedAsync(nextBinding, pair, newPlan, newerRequest);
                newer.Evidence.InsightUpdatedAt.Should().Be(newVersion);
                await nextDispatcher.StageReviewedBatchAsync([newer], ct);
                (await restartDispatcher.ReadPendingInsightsAsync(projectId, ct)).Where(item => item.InsightId == pair.InsightId)
                    .Should().ContainSingle().Which.ReviewedUpdatedAt.Should().Be(newVersion);

                var rejected = await dispatcher.CompleteAsync(preparedOlder!, ct);
                rejected.Outcome.Should().Be(ConversationInsightSkipOutcome.EvidenceChanged);
                rejected.Receipt.Should().BeNull();
                (await restartDispatcher.FindReceiptAsync(older, owner.WorkerId, ct)).Should().BeNull();
                var unchanged = await restartDb.ConversationInsights.AsNoTracking().SingleAsync(row => row.Id == pair.InsightId, ct);
                unchanged.PromotionStatus.Should().Be(ConversationPromotionStatus.Deferred);
                unchanged.UpdatedAt.Should().Be(newVersion);
                (await restartDispatcher.ReadPendingInsightsAsync(projectId, ct)).Where(item => item.InsightId == pair.InsightId)
                    .Should().ContainSingle().Which.ReviewedUpdatedAt.Should().Be(newVersion);
                (await ReadSkipAuditsAsync()).Should().BeEmpty();

                var newerItem = PlanItem(newPlan, pair.InsightId);
                var applied = (await nextBatch.ExecuteAsync(newerRequest, [newerItem], handoffWindow, nextWorker, ct))
                    .Should().ContainSingle().Which;
                applied.Disposition.Should().Be(ScheduledGovernanceInsightBatchDisposition.Applied);
                applied.Receipt.Should().NotBeNull();
                var replayed = (await restartBatch.ExecuteAsync(newerRequest, [newerItem], handoffWindow, Guid.NewGuid(), ct))
                    .Should().ContainSingle().Which;
                replayed.Should().Be(new ScheduledGovernanceInsightBatchItem(
                    newerItem.ItemKey, ScheduledGovernanceInsightBatchDisposition.Replayed, applied.Receipt));
                (await restartDispatcher.FindReceiptAsync(older, owner.WorkerId, ct)).Should().BeNull();
                (await restartDispatcher.ReadPendingInsightsAsync(projectId, ct)).Should().NotContain(item => item.InsightId == pair.InsightId);
                var terminal = await restartDb.ConversationInsights.AsNoTracking().SingleAsync(row => row.Id == pair.InsightId, ct);
                terminal.PromotionStatus.Should().Be(ConversationPromotionStatus.Skipped);
                terminal.GovernanceRunId.Should().Be(newer.RunId);
                using var audit = JsonDocument.Parse((await ReadSkipAuditsAsync()).Should().ContainSingle().Which);
                audit.RootElement.GetProperty("governanceRunId").GetString().Should().Be(newer.RunId);

                Task<List<string>> ReadSkipAuditsAsync() => restartDb.SecurityAuditEvents.AsNoTracking()
                    .Where(row => row.TenantId == user.TenantId && row.ActorUserId == user.Id &&
                        row.EventType == SecurityAuditEventType.ConversationInsightGovernanceUpdated && row.Outcome == "Skipped" &&
                        EF.Functions.JsonContains(row.DetailsJson, auditBinding))
                    .Select(row => row.DetailsJson).ToListAsync(ct);
            }

            Task<DateTimeOffset> ReadDatabaseTimeAsync() =>
                db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

            async Task WaitForDatabaseTimeAsync(DateTimeOffset targetTime)
            {
                while (await ReadDatabaseTimeAsync() < targetTime)
                    await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            }

            static Task<ConversationInsightSemanticEvidence?> UnexpectedRead(ConversationInsightResult _, CancellationToken __) =>
                throw new InvalidOperationException("A worker must not read an Insight without its own claim.");

            GovernanceBatchExecuteRequest ReviewRequest(KnowledgeReviewResult plan) =>
                ScheduledRequest(plan.GovernanceRunId, projectId, plan.DurableMemoryCoverage!.SnapshotToken,
                    [GovernanceBatchActionType.ConversationInsightDisposition]);

            static ScheduledGovernanceDeferredInsightReview CreateReviewBinding(IServiceProvider provider) =>
                new(provider.GetRequiredService<IRequestActorAccessor>(), provider.GetRequiredService<IGovernanceRunReceiptService>(),
                    provider.GetRequiredService<IDurableMemoryGovernanceService>());

            async Task<ScheduledGovernanceReviewedInsight> ReviewedAsync(ScheduledGovernanceDeferredInsightReview binding,
                (Guid InsightId, Guid MemoryId) pair, KnowledgeReviewResult plan, GovernanceBatchExecuteRequest? batchRequest = null)
            {
                var item = PlanItem(plan, pair.InsightId);
                item.RelatedResourceIds.Should().Equal(pair.MemoryId);
                item.SemanticEvidenceHash.Should().NotBeNullOrWhiteSpace();
                var bound = await binding.TryBindAsync(batchRequest ?? ReviewRequest(plan), item, ct);
                bound.Should().NotBeNull();
                bound!.Evidence.MemoryId.Should().Be(pair.MemoryId);
                return bound;
            }

            static GovernanceReviewItem PlanItem(KnowledgeReviewResult plan, Guid insightId) =>
                plan.GovernancePlan.Single(item => item.AuthorityResourceId == insightId);

            static async Task<ConversationInsightSemanticEvidence?> RevalidateAsync(
                MemoryDbContext workerDb, ContextHubRequestActor currentActor, ScheduledGovernanceReviewedInsight approved,
                CancellationToken token)
            {
                var current = await workerDb.ConversationInsights.AsNoTracking().SingleAsync(row => row.Id == approved.InsightId, token);
                var proof = await GovernanceEvidenceFingerprint.ReadChangedDeferredInsightEvidenceAsync(
                    workerDb, currentActor, current, DateTimeOffset.UtcNow, token);
                return proof?.MemoryId == approved.Evidence.MemoryId && proof?.Hash == approved.Evidence.DeferredEvidenceHash
                    ? approved.Evidence
                    : null;
            }
        }
        else
        {
            var result = await executor.ExecuteAsync(
                ScheduledRequest(newRun, projectId, fresh.DurableMemoryCoverage!.SnapshotToken,
                    [GovernanceBatchActionType.ConversationInsightDisposition]), CancellationToken.None);
            result.ErrorCode.Should().Be(GovernanceBatchErrorCode.None, result.StoppedReason);
            result.Items.Should().Contain(x => x.ResourceId == insight.Id && x.Disposition == GovernanceBatchItemDisposition.Applied &&
                x.SemanticAutoResolved);
        }
        var afterExecute = await db.ConversationInsights.AsNoTracking().SingleAsync(x => x.Id == insight.Id);
        afterExecute.PromotionStatus.Should().Be(ConversationPromotionStatus.Skipped);
        afterExecute.GovernanceRetryCount.Should().Be(before.GovernanceRetryCount);
        afterExecute.GovernanceRunId.Should().Be(newRun);

        async Task<(Guid InsightId, Guid MemoryId)> AddDeferredPairAsync(string label)
        {
            var extra = new ConversationInsight
            {
                SessionId = session.Id,
                CheckpointId = checkpoint.Id,
                TenantId = user.TenantId,
                OwnerUserId = user.Id,
                ConversationId = session.ConversationId,
                TurnId = session.LastTurnId,
                ProjectId = projectId,
                ProjectName = projectId,
                SourceSystem = session.SourceSystem,
                SourceRef = checkpoint.SourceRef,
                SourceKind = ConversationSourceKind.AgentSupplemental,
                InsightType = ConversationInsightType.Episode,
                Title = $"Deferred Insight for {label}",
                Content = $"Independent synthetic evidence for {label}.",
                Summary = $"Independent synthetic evidence for {label}.",
                Importance = .5m,
                Confidence = .99m,
                DedupKey = $"{projectId}-{label}",
                PromotionStatus = ConversationPromotionStatus.Pending,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.ConversationInsights.Add(extra);
            await db.SaveChangesAsync();
            await conversation.SetInsightDispositionAsync(
                new ConversationInsightDispositionRequest(extra.Id, ConversationInsightDisposition.Deferred, "Waiting for durable evidence."),
                CancellationToken.None);
            var memory = CreateRetentionCandidate(user, projectId);
            memory.Title = extra.Title;
            memory.Content = extra.Content;
            memory.Summary = extra.Summary;
            memory.Importance = extra.Importance;
            memory.Confidence = extra.Confidence;
            memory.AuthorityState = MemoryAuthorityState.Current;
            memory.ValidFrom = now;
            db.MemoryItems.Add(memory);
            await db.SaveChangesAsync();
            return (extra.Id, memory.Id);
        }
    }

    private static async Task AssertInsightClaimRevocationAsync(IServiceProvider services, TenantUser user,
        ConversationInsight insight, ScheduledGovernanceClaimedInsightReader reader, ScheduledGovernanceResourceClaimStore claims,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var revocationScope = services.CreateScope();
        var revoker = revocationScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var grant = new TenantProjectGrant { TenantId = user.TenantId, ProjectId = insight.ProjectId, CanRead = true, CanWrite = false };
        revoker.TenantProjectGrants.Add(grant);
        await revoker.SaveChangesAsync(cancellationToken);

        var worker = Guid.NewGuid();
        var run = $"revoked-insight-{worker:N}";
        var denied = await reader.TryReadAsync(insight.ProjectId, insight.Id, worker, run, now.AddMinutes(10),
            now.AddMinutes(2), cancellationToken);
        denied.Should().BeNull();
        (await ReadFenceAsync(activeOnly: false, cancellationToken)).Should().Be(0);

        grant.CanWrite = true;
        await revoker.SaveChangesAsync(cancellationToken);
        var stale = await reader.TryReadAsync(insight.ProjectId, insight.Id, worker, run, now.AddMinutes(10),
            now.AddMinutes(2), cancellationToken, reviewedUpdatedAt: DateTimeOffset.UnixEpoch);
        stale.Should().BeNull();
        (await ReadFenceAsync(activeOnly: false, cancellationToken)).Should().Be(0);

        var probe = new RevokeGrantBeforeInsightContent(async token =>
        {
            (await ReadFenceAsync(activeOnly: true, token)).Should().BeGreaterThan(0);
            grant.CanRead = false;
            await revoker.SaveChangesAsync(token);
        });
        var options = new DbContextOptionsBuilder<MemoryDbContext>(
            services.GetRequiredService<DbContextOptions<MemoryDbContext>>()).AddInterceptors(probe).Options;
        await using var guardedDb = new MemoryDbContext(options);
        var guardedConversation = ActivatorUtilities.CreateInstance<ConversationAutomationService>(services, guardedDb);
        var guardedReader = new ScheduledGovernanceClaimedInsightReader(guardedDb,
            services.GetRequiredService<IRequestActorAccessor>(), guardedConversation, claims, TimeProvider.System);
        var revokedWhileClaimed = await guardedReader.TryReadAsync(insight.ProjectId, insight.Id, worker, run, now.AddMinutes(10),
            now.AddMinutes(2), cancellationToken);
        revokedWhileClaimed.Should().BeNull();
        probe.ReadAttempts.Should().Be(1);
        (await ReadFenceAsync(activeOnly: true, cancellationToken)).Should().Be(0);

        revoker.TenantProjectGrants.Remove(grant);
        await revoker.SaveChangesAsync(cancellationToken);

        Task<long> ReadFenceAsync(bool activeOnly, CancellationToken token) =>
            revoker.Database.SqlQuery<long>($"""
                SELECT COALESCE(MAX(fence), 0) AS "Value"
                FROM authority.scheduled_governance_resource_claims
                WHERE tenant_id = {user.TenantId} AND resource_id = {insight.Id}
                    AND (NOT {activeOnly} OR owner_user_id IS NOT NULL)
                """).SingleAsync(token);
    }

    private sealed class RevokeGrantBeforeInsightContent(Func<CancellationToken, Task> revoke) : DbCommandInterceptor
    {
        public int ReadAttempts { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("conversation_insights", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains(".content", StringComparison.OrdinalIgnoreCase))
            {
                ReadAttempts++;
                await revoke(cancellationToken);
            }

            return result;
        }
    }

    private static async Task<TenantUser> CreateReviewGrantOwnerAsync(MemoryDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var tenant = new Tenant
        {
            Id = id,
            Slug = $"review-acl-{id:N}"[..28],
            DisplayName = "Isolated governance review grants",
            Status = TenantStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        var user = new TenantUser
        {
            TenantId = tenant.Id,
            Username = "review-grant-owner",
            DisplayName = "Review grant owner",
            Role = TenantUserRole.Admin,
            Status = TenantUserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.AddRange(tenant, user);
        await db.SaveChangesAsync();
        return user;
    }

    private static ContextHubRequestActor ScheduledActor(TenantUser user)
        => new(
            user.TenantId,
            user.Id,
            user.Username,
            user.Role,
            [
                SecurityScopes.MemoryRead,
                SecurityScopes.MemoryWrite,
                SecurityScopes.PreferencesRead,
                SecurityScopes.ScheduledGovernance
            ],
            [],
            IsAuthenticated: true);

    private static ContextHubRequestActor GenericAdminActor(TenantUser user)
        => new(
            user.TenantId,
            user.Id,
            user.Username,
            user.Role,
            [
                SecurityScopes.MemoryRead,
                SecurityScopes.MemoryWrite,
                SecurityScopes.PreferencesRead,
                SecurityScopes.PreferencesWrite,
                SecurityScopes.GovernanceTrackerManage
            ],
            [],
            IsAuthenticated: true);

    private static MemoryItem CreateRetentionCandidate(TenantUser user, string projectId)
    {
        var now = DateTimeOffset.UtcNow;
        return new MemoryItem
        {
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ProjectId = projectId,
            ExternalKey = $"scheduled-valid:{Guid.NewGuid():N}",
            Scope = MemoryScope.Project,
            MemoryType = MemoryType.Episode,
            Title = "Deterministic disposable episode",
            Content = "A bounded test-only retention candidate.",
            Summary = "Deterministic disposable episode.",
            SourceType = "test",
            SourceRef = "integration://scheduled-valid",
            Tags = ["synthetic-disposable"],
            Importance = 0.10m,
            Confidence = 0.20m,
            Status = MemoryStatus.Active,
            MetadataJson = "{}",
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static GovernanceBatchExecuteRequest ScheduledRequest(
        string runId,
        string projectId,
        string snapshotToken,
        IReadOnlyList<GovernanceBatchActionType> actions,
        bool dryRun = false)
        => new(
            runId,
            [projectId],
            snapshotToken,
            MaxMutations: 100,
            MaxDurationSeconds: 60,
            AllowedActionTypes: actions,
            MaxRiskLevel: GovernanceBatchRiskLevel.Low,
            DryRun: dryRun,
            AllowHardDelete: false,
            ExecutionMode: GovernanceBatchExecutionMode.Scheduled)
        {
            ReceiptContractIdentity = CurrentScheduledReceiptIdentity()
        };

    private static KnowledgeReviewRequest ScheduledReviewRequest(string projectId, string runId)
        => new([projectId], LimitPerSection: 200, GovernanceRunId: runId)
        {
            ReceiptContractIdentity = CurrentScheduledReceiptIdentity()
        };

    private static async Task RecordReversibleDecisionAsync(
        IServiceProvider services,
        KnowledgeReviewResult review)
    {
        var durable = review.DurableMemoryCoverage
            ?? throw new InvalidOperationException("Scheduled test review requires durable coverage.");
        var sharedOccurrences = durable.GovernanceProjectIds.Count(ProjectContext.IsShared);
        var userOccurrences = durable.GovernanceProjectIds.Count(ProjectContext.IsUser);
        var countInvariant = new ScheduledGovernanceCountInvariant(
            durable.AuthorizedGovernanceDurableMemoryCount,
            durable.GovernanceCoveredDurableMemoryCount,
            durable.ScannedCount,
            durable.TotalCount,
            sharedOccurrences,
            userOccurrences,
            userOccurrences == 0,
            durable.CountInvariantSatisfied && sharedOccurrences == 1 && userOccurrences == 0);
        var result = new ScheduledGovernanceReviewResult(
            review.GovernanceRunId,
            review.IsReReview,
            ScheduledGovernanceDecision.ReversibleExecutionRequired,
            durable.SnapshotToken,
            countInvariant,
            CoverageComplete: true,
            CandidateCount: Math.Max(1, review.CandidateCount),
            ReversibleExecutionCount: 1,
            HumanDecisionCount: 0,
            GovernedExceptionCount: review.GovernedExceptionCount,
            BusinessWorkItemActionableCount: review.Convergence.BusinessWorkItemActionableCount,
            ResolvedProjectIds: durable.GovernanceProjectIds,
            ScheduledGovernanceContract.ToolContractVersion,
            ScheduledGovernanceContract.SchemaHash,
            ScheduledGovernanceContract.PublishedCatalogVersion,
            CurrentReviewHumanDecisionCandidateCount: 0,
            GovernedRequiresUserDecisionExceptionCount: review.Convergence.RequiresUserDecisionCount,
            GovernedHostBlockedExceptionCount: review.Convergence.HostBlockedCount,
            GovernedDeferredExceptionCount: review.Convergence.DeferredCount,
            ExceptionDelta: new GovernanceExceptionDeltaResult(0, 0, 0, 0),
            RuntimeIdentity: ScheduledGovernanceContract.RuntimeIdentity);
        await services.GetRequiredService<IGovernanceRunReceiptService>()
            .RecordScheduledDecisionAsync(result, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    private static GovernanceReceiptContractIdentity CurrentScheduledReceiptIdentity()
        => new(
            ScheduledGovernanceContract.ToolContractVersion,
            ScheduledGovernanceContract.SchemaHash,
            ScheduledGovernanceContract.PublishedCatalogVersion);
}
