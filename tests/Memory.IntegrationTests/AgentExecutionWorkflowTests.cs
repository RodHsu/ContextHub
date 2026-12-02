using System.Data.Common;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class AgentExecutionWorkflowTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Claim_checkpoint_complete_should_replay_exactly_and_leave_work_item_business_state_unchanged()
    {
        var projectId = $"agent-execution-{Guid.NewGuid():N}";
        Guid workItemId;
        await using (var setup = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(setup.ServiceProvider);
            var workItems = setup.ServiceProvider.GetRequiredService<IProjectWorkItemService>();
            var workItem = await workItems.CreateAsync(new(projectId, "Implement isolated task", "Agent execution fixture", ["agent-execution"], ["preserve business state"], 80), CancellationToken.None);
            workItemId = workItem.Id;
            var service = setup.ServiceProvider.GetRequiredService<IAgentExecutionService>();
            await service.PrepareAsync(Prepare(workItemId, projectId, "repo-one", "prepare-1"), CancellationToken.None);
        }

        AgentExecutionClaimResult claimed;
        await using (var worker = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(worker.ServiceProvider);
            var service = worker.ServiceProvider.GetRequiredService<IAgentExecutionService>();
            var request = Claim(projectId, "repo-one", "worker-a", "claim-1");
            claimed = await service.ClaimNextAsync(request, CancellationToken.None);
            claimed.HasExecution.Should().BeTrue();
            claimed.Execution!.Status.Should().Be(AgentExecutionStatus.Claimed);

            var replay = await service.ClaimNextAsync(request, CancellationToken.None);
            replay.Replayed.Should().BeTrue();
            replay.Execution!.Id.Should().Be(claimed.Execution.Id);
            replay.LeaseToken.Should().Be(claimed.LeaseToken);

            var checkpoint = await service.CheckpointAsync(new(
                claimed.Execution.Id, "worker-a", claimed.LeaseToken!, claimed.Execution.LeaseVersion,
                "tests", "focused validation passed", ["test:focused"], 300, "checkpoint-1"), CancellationToken.None);
            checkpoint.Execution.Status.Should().Be(AgentExecutionStatus.Running);
            checkpoint.Replayed.Should().BeFalse();

            var checkpointReplay = await service.CheckpointAsync(new(
                claimed.Execution.Id, "worker-a", claimed.LeaseToken!, claimed.Execution.LeaseVersion,
                "tests", "focused validation passed", ["test:focused"], 300, "checkpoint-1"), CancellationToken.None);
            checkpointReplay.Replayed.Should().BeTrue();

            var completed = await service.CompleteAsync(new(
                claimed.Execution.Id, "worker-a", claimed.LeaseToken!, claimed.Execution.LeaseVersion,
                "Completed", "Execution evidence recorded", ["test:full"], false, "complete-1"), CancellationToken.None);
            completed.Execution.Status.Should().Be(AgentExecutionStatus.Completed);
        }

        await using var verify = environment.GetFactory().Services.CreateAsyncScope();
        UseAgentActor(verify.ServiceProvider);
        var db = verify.ServiceProvider.GetRequiredService<MemoryDbContext>();
        (await db.ProjectWorkItems.SingleAsync(x => x.Id == workItemId)).Status.Should().Be(ProjectWorkItemStatus.Pending);
        var events = await db.AgentExecutionEvents.Where(x => x.ExecutionId == claimed.Execution!.Id).OrderBy(x => x.Sequence).ToListAsync();
        events.Select(x => x.EventType).Should().ContainInOrder(
            AgentExecutionEventType.Prepared,
            AgentExecutionEventType.Claimed,
            AgentExecutionEventType.Checkpoint,
            AgentExecutionEventType.Completed);
        events.Select(x => x.Sequence).Should().OnlyHaveUniqueItems();
    }

    [DockerRequiredFact]
    public async Task Concurrent_workers_should_have_one_winner_and_stale_or_foreign_lease_should_fail_closed()
    {
        var projectId = $"agent-race-{Guid.NewGuid():N}";
        await using (var setup = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(setup.ServiceProvider);
            var workItem = await setup.ServiceProvider.GetRequiredService<IProjectWorkItemService>().CreateAsync(
                new(projectId, "Race fixture", string.Empty, [], [], 100), CancellationToken.None);
            await setup.ServiceProvider.GetRequiredService<IAgentExecutionService>().PrepareAsync(
                Prepare(workItem.Id, projectId, "repo-race", "prepare-race"), CancellationToken.None);
        }

        async Task<AgentExecutionClaimResult> ClaimFromAsync(string worker, string key)
        {
            await using var scope = environment.GetFactory().Services.CreateAsyncScope();
            UseAgentActor(scope.ServiceProvider);
            return await scope.ServiceProvider.GetRequiredService<IAgentExecutionService>().ClaimNextAsync(
                Claim(projectId, "repo-race", worker, key), CancellationToken.None);
        }

        var results = await Task.WhenAll(ClaimFromAsync("worker-a", "race-a"), ClaimFromAsync("worker-b", "race-b"));
        results.Count(x => x.HasExecution).Should().Be(1);
        results.Count(x => x.Outcome == "NoEligibleWork").Should().Be(1);
        var winner = results.Single(x => x.HasExecution);

        await using var mutationScope = environment.GetFactory().Services.CreateAsyncScope();
        UseAgentActor(mutationScope.ServiceProvider);
        var service = mutationScope.ServiceProvider.GetRequiredService<IAgentExecutionService>();
        var foreign = () => service.HeartbeatAsync(new(
            winner.Execution!.Id, "foreign-worker", winner.LeaseToken!, winner.Execution.LeaseVersion, 300, "foreign-heartbeat"), CancellationToken.None);
        await foreign.Should().ThrowAsync<UnauthorizedAccessException>();

        var staleVersion = () => service.HeartbeatAsync(new(
            winner.Execution!.Id, winner.Execution.ClaimedByAgentId, winner.LeaseToken!, winner.Execution.LeaseVersion + 1, 300, "stale-heartbeat"), CancellationToken.None);
        await staleVersion.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [DockerRequiredFact]
    public async Task Concurrent_project_alias_claims_should_serialize_and_preserve_one_valid_lease()
    {
        var projectId = $"agent-alias-race-{Guid.NewGuid():N}";
        var alias = projectId.ToUpperInvariant();
        ProjectContext.Matches(projectId, alias).Should().BeTrue();
        Guid executionId;
        ProjectWorkItem businessBefore;
        AgentExecution executionBefore;
        long eventMaxBefore;
        int eventCountBefore;
        int snapshotCountBefore;
        await using (var setup = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(setup.ServiceProvider);
            var workItem = await setup.ServiceProvider.GetRequiredService<IProjectWorkItemService>().CreateAsync(
                new(projectId, "Alias claim race fixture", string.Empty, [], [], 100), CancellationToken.None);
            var prepared = await setup.ServiceProvider.GetRequiredService<IAgentExecutionService>().PrepareAsync(
                Prepare(workItem.Id, projectId, "repo-alias-race", "alias-prepare"), CancellationToken.None);
            executionId = prepared.Id;
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            businessBefore = await db.ProjectWorkItems.AsNoTracking().SingleAsync(x => x.Id == workItem.Id);
            executionBefore = await db.AgentExecutions.AsNoTracking().SingleAsync(x => x.Id == executionId);
            eventMaxBefore = await db.AgentExecutionEvents.Where(x => x.ExecutionId == executionId)
                .Select(x => (long?)x.Sequence).MaxAsync() ?? 0;
            eventCountBefore = await db.AgentExecutionEvents.CountAsync(x => x.ExecutionId == executionId);
            snapshotCountBefore = await db.AgentExecutionResolutionSnapshots.CountAsync(x => x.ExecutionId == executionId);
        }

        var schedule = new AliasClaimSchedule();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<AgentExecutionClaimResult>? firstClaim = null;
        Task<AgentExecutionClaimResult>? secondClaim = null;
        Exception? primaryFailure = null;
        async Task<AgentExecutionClaimResult> ClaimFromAsync(bool first, string spelling, string worker, string key)
        {
            await using var scope = environment.GetFactory().Services.CreateAsyncScope();
            UseAgentActor(scope.ServiceProvider);
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            await db.Database.OpenConnectionAsync(cancellation.Token);
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            (first ? schedule.FirstBackend : schedule.SecondBackend).TrySetResult(connection.ProcessID);
            var originalResolver = scope.ServiceProvider.GetRequiredService<IAgentExecutionResourceResolver>();
            var resolver = new PausedAliasClaimResolver(originalResolver, schedule, first);
            var service = ActivatorUtilities.CreateInstance<AgentExecutionService>(scope.ServiceProvider, resolver);
            return await service.ClaimNextAsync(
                Claim(spelling, "repo-alias-race", worker, key), cancellation.Token);
        }

        try
        {
            firstClaim = ClaimFromAsync(true, projectId, "alias-worker-a", "alias-claim-a");
            await schedule.FirstResolverEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            secondClaim = ClaimFromAsync(false, alias, "alias-worker-b", "alias-claim-b");
            var firstPid = await schedule.FirstBackend.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var secondPid = await schedule.SecondBackend.Task.WaitAsync(TimeSpan.FromSeconds(15));
            firstPid.Should().NotBe(secondPid);

            // Observe a real advisory-lock wait, or prove that the second call passed the lock.
            // On the old raw key, keep B before its real resolver until A has committed so
            // duplicate event/snapshot sequence errors cannot accidentally hide the stale claim.
            var secondWaitedForFirst = await WaitForAliasClaimLockOrResolverAsync(
                environment.GetFactory().Services.GetRequiredService<NpgsqlDataSource>(),
                firstPid, secondPid, schedule.SecondResolverEntered.Task, cancellation.Token);
            schedule.ReleaseFirst.TrySetResult();
            var first = await firstClaim.WaitAsync(TimeSpan.FromSeconds(15));
            schedule.ReleaseSecond.TrySetResult();
            var second = await secondClaim.WaitAsync(TimeSpan.FromSeconds(15));

            var secondOutcome = second.Outcome switch
            {
                "Claimed" => "Claimed",
                "NoEligibleWork" => "NoEligibleWork",
                _ => "Other"
            };
            secondWaitedForFirst.Should().BeTrue(
                "equivalent project spellings must share the transaction lock; " +
                "observed lockWait={0}; firstHasExecution={1}; secondHasExecution={2}; secondOutcome={3}",
                secondWaitedForFirst, first.HasExecution, second.HasExecution, secondOutcome);
            first.HasExecution.Should().BeTrue();
            second.HasExecution.Should().BeFalse();
            second.Outcome.Should().Be("NoEligibleWork");
            (second.LeaseToken is null).Should().BeTrue();
            (first.LeaseToken is { Length: > 0 }).Should().BeTrue();
            first.Execution!.LeaseVersion.Should().Be(executionBefore.LeaseVersion + 1);

            await using (var verify = environment.GetFactory().Services.CreateAsyncScope())
            {
                UseAgentActor(verify.ServiceProvider);
                var db = verify.ServiceProvider.GetRequiredService<MemoryDbContext>();
                var stored = await db.AgentExecutions.AsNoTracking().SingleAsync(x => x.Id == executionId);
                stored.Status.Should().Be(AgentExecutionStatus.Claimed);
                stored.ClaimedByAgentId.Should().Be("alias-worker-a");
                stored.LeaseVersion.Should().Be(first.Execution.LeaseVersion);
                stored.LeaseExpiresAt.Should().NotBeNull();
                var tokenMatches = CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(stored.LeaseTokenHash),
                    SHA256.HashData(Encoding.UTF8.GetBytes(first.LeaseToken!)));
                tokenMatches.Should().BeTrue("only the successful caller's lease may remain valid");
                (await db.AgentExecutions.CountAsync(x => x.WorkItemId == stored.WorkItemId &&
                    (x.Status == AgentExecutionStatus.Claimed || x.Status == AgentExecutionStatus.Running))).Should().Be(1);
                var snapshots = await db.AgentExecutionResolutionSnapshots.AsNoTracking()
                    .Where(x => x.ExecutionId == executionId).ToArrayAsync();
                snapshots.Length.Should().Be(snapshotCountBefore + 1);
                snapshots.Select(x => (x.Attempt, x.ResolutionSequence)).Should().OnlyHaveUniqueItems();
                var events = await db.AgentExecutionEvents.AsNoTracking().Where(x => x.ExecutionId == executionId)
                    .OrderBy(x => x.Sequence).Select(x => new { x.Sequence, x.EventType }).ToArrayAsync();
                events.Length.Should().Be(eventCountBefore + 2);
                events.Select(x => x.Sequence).Should().OnlyHaveUniqueItems();
                events.Skip(eventCountBefore).Select(x => x.Sequence).Should()
                    .Equal(eventMaxBefore + 1, eventMaxBefore + 2);
                events.Skip(eventCountBefore).Select(x => x.EventType).Should()
                    .Equal(AgentExecutionEventType.ResourcesResolved, AgentExecutionEventType.Claimed);
                var businessAfter = await db.ProjectWorkItems.AsNoTracking().SingleAsync(x => x.Id == stored.WorkItemId);
                businessAfter.Status.Should().Be(businessBefore.Status);
                businessAfter.UpdatedAt.Should().Be(businessBefore.UpdatedAt);
                businessAfter.Title.Should().Be(businessBefore.Title);
                businessAfter.Priority.Should().Be(businessBefore.Priority);
            }

            async Task<AgentExecutionMutationResult> HeartbeatFromAsync(string worker, long version, string key)
            {
                await using var scope = environment.GetFactory().Services.CreateAsyncScope();
                UseAgentActor(scope.ServiceProvider);
                return await scope.ServiceProvider.GetRequiredService<IAgentExecutionService>().HeartbeatAsync(
                    new(executionId, worker, first.LeaseToken!, version, 300, key), cancellation.Token);
            }

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                HeartbeatFromAsync("foreign-worker", first.Execution.LeaseVersion, "alias-foreign-heartbeat"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                HeartbeatFromAsync("alias-worker-a", first.Execution.LeaseVersion + 1, "alias-stale-heartbeat"));
            var heartbeat = await HeartbeatFromAsync("alias-worker-a", first.Execution.LeaseVersion, "alias-valid-heartbeat");
            heartbeat.Execution.Status.Should().Be(AgentExecutionStatus.Running);
        }
        catch (Exception failure)
        {
            primaryFailure = failure;
        }
        finally
        {
            schedule.ReleaseFirst.TrySetResult();
            schedule.ReleaseSecond.TrySetResult();
            cancellation.Cancel();
            foreach (var claim in new[] { firstClaim, secondClaim }.OfType<Task<AgentExecutionClaimResult>>())
            {
                try
                {
                    await claim.WaitAsync(TimeSpan.FromSeconds(15));
                }
                catch (Exception cleanupFailure)
                {
                    if (primaryFailure is null) primaryFailure = cleanupFailure;
                    else primaryFailure.Data["AliasClaimCleanupFailureType"] = cleanupFailure.GetType().FullName;
                }
            }
        }

        if (primaryFailure is not null) ExceptionDispatchInfo.Capture(primaryFailure).Throw();
    }

    [DockerRequiredFact]
    public async Task Concurrent_prepare_replay_should_create_one_execution_and_management_cancel_should_be_idempotent()
    {
        var projectId = $"agent-prepare-{Guid.NewGuid():N}";
        Guid workItemId;
        await using (var setup = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(setup.ServiceProvider);
            var workItem = await setup.ServiceProvider.GetRequiredService<IProjectWorkItemService>().CreateAsync(
                new(projectId, "Prepare replay fixture", string.Empty, [], [], 70), CancellationToken.None);
            workItemId = workItem.Id;
        }

        var request = Prepare(workItemId, projectId, "repo-prepare", "same-prepare-key");
        async Task<AgentExecutionResult> PrepareFromAsync()
        {
            await using var scope = environment.GetFactory().Services.CreateAsyncScope();
            UseAgentActor(scope.ServiceProvider);
            return await scope.ServiceProvider.GetRequiredService<IAgentExecutionService>().PrepareAsync(request, CancellationToken.None);
        }

        var prepared = await Task.WhenAll(PrepareFromAsync(), PrepareFromAsync());
        prepared.Select(item => item.Id).Distinct().Should().ContainSingle();

        await using var manager = environment.GetFactory().Services.CreateAsyncScope();
        UseAgentActor(manager.ServiceProvider);
        var service = manager.ServiceProvider.GetRequiredService<IAgentExecutionService>();
        var cancelRequest = new AgentExecutionCancelRequest(
            prepared[0].Id,
            "SupersededByAuthority",
            "Management cancellation fixture",
            ["test:cancel"],
            "cancel-prepare");
        var actorAccessor = manager.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var managerActor = actorAccessor.Current;
        actorAccessor.Current = managerActor with
        {
            Role = TenantUserRole.Member,
            Scopes = [SecurityScopes.AgentExecutionsRead, SecurityScopes.AgentExecutionsWrite],
            AllowedProjectIds = [projectId]
        };
        await FluentActions.Awaiting(() => service.CancelAsync(cancelRequest, CancellationToken.None))
            .Should().ThrowAsync<UnauthorizedAccessException>();
        actorAccessor.Current = managerActor with
        {
            Role = TenantUserRole.Member,
            Scopes = [SecurityScopes.AgentExecutionsManage],
            AllowedProjectIds = ["another-project"]
        };
        await FluentActions.Awaiting(() => service.CancelAsync(cancelRequest, CancellationToken.None))
            .Should().ThrowAsync<UnauthorizedAccessException>();
        actorAccessor.Current = managerActor;
        var cancelled = await service.CancelAsync(cancelRequest, CancellationToken.None);
        cancelled.Execution.Status.Should().Be(AgentExecutionStatus.Cancelled);
        cancelled.Replayed.Should().BeFalse();
        var replay = await service.CancelAsync(cancelRequest, CancellationToken.None);
        replay.Replayed.Should().BeTrue();
        replay.Execution.Id.Should().Be(cancelled.Execution.Id);

        var db = manager.ServiceProvider.GetRequiredService<MemoryDbContext>();
        (await db.AgentExecutions.CountAsync(item => item.WorkItemId == workItemId)).Should().Be(1);
        (await db.ProjectWorkItems.SingleAsync(item => item.Id == workItemId)).Status.Should().Be(ProjectWorkItemStatus.Pending);
        (await db.AgentExecutionEvents.CountAsync(item => item.ExecutionId == cancelled.Execution.Id && item.EventType == AgentExecutionEventType.Cancelled)).Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Revoked_pinned_skill_should_block_execution_on_heartbeat_without_changing_work_item_status()
    {
        var projectId = $"agent-skill-{Guid.NewGuid():N}";
        var repositoryId = $"repo-skill-{Guid.NewGuid():N}";
        var executionId = Guid.NewGuid();
        Guid workItemId;
        Guid skillVersionId;
        Guid resolutionId;

        await using (var setup = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(setup.ServiceProvider);
            var workItems = setup.ServiceProvider.GetRequiredService<IProjectWorkItemService>();
            var workItem = await workItems.CreateAsync(new(
                projectId,
                "Execute with a pinned Skill",
                "AgentExecution and Skills runtime integration fixture",
                ["agent-execution", "skills"],
                ["revocation blocks execution"],
                90), CancellationToken.None);
            workItemId = workItem.Id;

            var skills = setup.ServiceProvider.GetRequiredService<ISkillService>();
            var imported = await ImportAndPublishSkillAsync(skills);
            skillVersionId = imported.Version.Id;
            await skills.ReindexAsync(new(
                "skill-search-v1",
                "deterministic",
                "1",
                0m,
                true,
                true,
                $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);
            var search = await skills.SearchForExecutionAsync(new(
                executionId,
                workItemId,
                projectId,
                repositoryId,
                "Codex",
                "Use the exact AgentExecution integration fixture Skill",
                ["agent", "execution", "integration"],
                ["agent-execution"],
                [],
                ["git"],
                [],
                [],
                new SkillSearchPolicy(TopN: 5, Threshold: 0m, MaxSearchRounds: 2, MaxSelectedSkills: 2),
                $"search-{Guid.NewGuid():N}",
                ExplicitSkillVersionId: skillVersionId), CancellationToken.None);
            search.Candidates.Should().Contain(item => item.SkillVersionId == skillVersionId);
            var selected = await skills.SelectAsync(new(
                search.ResolutionId,
                [skillVersionId],
                "Exact runtime integration fixture",
                $"select-{Guid.NewGuid():N}"), CancellationToken.None);
            selected.PinnedVersions.Should().ContainSingle(item => item.SkillVersionId == skillVersionId);
            resolutionId = search.ResolutionId;

            setup.ServiceProvider.GetRequiredService<MemoryDbContext>().ChangeTracker.Clear();
            var executions = setup.ServiceProvider.GetRequiredService<IAgentExecutionService>();
            var prepared = await executions.PrepareAsync(
                Prepare(workItemId, projectId, repositoryId, "prepare-skill") with
                {
                    ExecutionId = executionId,
                    SkillResolutionId = resolutionId,
                    AllowedActions = []
                },
                CancellationToken.None);
            prepared.Package.SkillSnapshot.Should().NotBeNull();
            prepared.Package.SkillSnapshot!.PinnedVersions.Should().ContainSingle(item => item.SkillVersionId == skillVersionId);
        }

        AgentExecutionClaimResult claim;
        await using (var worker = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(worker.ServiceProvider);
            var executions = worker.ServiceProvider.GetRequiredService<IAgentExecutionService>();
            var missingTool = await executions.ClaimNextAsync(
                Claim(projectId, repositoryId, "worker-without-tool", "claim-skill-missing-tool"), CancellationToken.None);
            missingTool.Outcome.Should().Be("NoEligibleWork");
            claim = await executions.ClaimNextAsync(
                Claim(projectId, repositoryId, "worker-skill", "claim-skill") with { AvailableTools = ["git"] }, CancellationToken.None);
            claim.HasExecution.Should().BeTrue();
        }

        await using (var revoker = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(revoker.ServiceProvider);
            await revoker.ServiceProvider.GetRequiredService<ISkillService>().ChangeLifecycleAsync(new(
                skillVersionId,
                SkillLifecycleStatus.Revoked,
                "Mid-execution security revocation fixture",
                $"revoke-{Guid.NewGuid():N}"), CancellationToken.None);
        }

        await using (var heartbeat = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(heartbeat.ServiceProvider);
            var result = await heartbeat.ServiceProvider.GetRequiredService<IAgentExecutionService>().HeartbeatAsync(new(
                executionId,
                "worker-skill",
                claim.LeaseToken!,
                claim.Execution!.LeaseVersion,
                300,
                "heartbeat-after-revoke",
                CurrentCapabilities: [],
                CurrentTools: ["git"]), CancellationToken.None);
            result.Outcome.Should().Be("BlockedBySkillPolicy");
            result.Execution.Status.Should().Be(AgentExecutionStatus.Blocked);
            result.SkillDecision.Should().Be(SkillExecutionSnapshotDecision.StopRevoked);
            result.SkillIssues.Should().Contain(item => item.SkillVersionId == skillVersionId && item.Reason == SkillRejectionReason.Revoked);
        }

        await using var verify = environment.GetFactory().Services.CreateAsyncScope();
        UseAgentActor(verify.ServiceProvider);
        var db = verify.ServiceProvider.GetRequiredService<MemoryDbContext>();
        (await db.ProjectWorkItems.SingleAsync(item => item.Id == workItemId)).Status.Should().Be(ProjectWorkItemStatus.Pending);
        (await db.AgentExecutionEvents.Where(item => item.ExecutionId == executionId).ToListAsync())
            .Should().Contain(item => item.EventType == AgentExecutionEventType.SkillSnapshotRevalidated);
    }

    [DockerRequiredFact]
    public async Task Skill_reresolve_should_block_heartbeat_without_renewing_stale_worker_authority()
    {
        var projectId = $"agent-skill-drift-{Guid.NewGuid():N}";
        var repositoryId = $"repo-skill-drift-{Guid.NewGuid():N}";
        var executionId = Guid.NewGuid();
        var (workItemId, skillVersionId) = await PreparePinnedSkillExecutionAsync(
            projectId,
            repositoryId,
            executionId,
            "Runtime tool drift must fail closed");

        AgentExecutionClaimResult claim;
        await using (var worker = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(worker.ServiceProvider);
            claim = await worker.ServiceProvider.GetRequiredService<IAgentExecutionService>().ClaimNextAsync(
                Claim(projectId, repositoryId, "worker-drift", "claim-skill-drift") with { AvailableTools = ["git"] },
                CancellationToken.None);
            claim.HasExecution.Should().BeTrue();
        }

        await using (var heartbeat = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(heartbeat.ServiceProvider);
            var result = await heartbeat.ServiceProvider.GetRequiredService<IAgentExecutionService>().HeartbeatAsync(new(
                executionId,
                "worker-drift",
                claim.LeaseToken!,
                claim.Execution!.LeaseVersion,
                300,
                "heartbeat-after-tool-drift",
                CurrentCapabilities: [],
                CurrentTools: []), CancellationToken.None);

            result.Outcome.Should().Be("BlockedBySkillPolicy");
            result.Execution.Status.Should().Be(AgentExecutionStatus.Blocked);
            result.Execution.LeaseExpiresAt.Should().BeNull();
            result.Execution.ClaimedByAgentId.Should().BeEmpty();
            result.SkillDecision.Should().Be(SkillExecutionSnapshotDecision.ReResolve);
            result.SkillIssues.Should().Contain(item => item.SkillVersionId == skillVersionId);
        }

        await using var verify = environment.GetFactory().Services.CreateAsyncScope();
        UseAgentActor(verify.ServiceProvider);
        var db = verify.ServiceProvider.GetRequiredService<MemoryDbContext>();
        (await db.ProjectWorkItems.SingleAsync(item => item.Id == workItemId)).Status.Should().Be(ProjectWorkItemStatus.Pending);
        var execution = await db.AgentExecutions.SingleAsync(item => item.Id == executionId);
        execution.Status.Should().Be(AgentExecutionStatus.Blocked);
        execution.LeaseTokenHash.Should().BeEmpty();
    }

    [DockerRequiredTheory]
    [InlineData("heartbeat", "grant-expiry")]
    [InlineData("checkpoint", "policy-deny")]
    [InlineData("complete", "foundation-deny")]
    [InlineData("complete", "version-expiry")]
    public async Task Credential_authority_drift_should_block_active_execution(string operation, string drift)
    {
        var projectId = $"agent-credential-{Guid.NewGuid():N}";
        const string repositoryId = "repo-credential";
        const string workerId = "credential-worker";
        var secret = new Secret { ProjectId = projectId, Name = "synthetic", NormalizedName = "synthetic", Revision = 2 };
        var requirement = new AgentExecutionResourceRequirement(Guid.NewGuid(), AgentExecutionResourceKind.Credential,
            secret.Id, AgentExecutionResourceResolutionMode.LogicalCurrent, Purpose: "integration:credential");
        var now = DateTimeOffset.UtcNow;
        var version = CredentialVersion(secret.Id, 2, now);
        Guid executionId;
        Guid workItemId;
        Guid foundationGrantId;
        Guid? secretGrantId = null;
        Guid? secretPolicyId = null;
        AuthorizationRuleUpsertRequest foundationRequest;
        await using (var setup = environment.GetFactory().Services.CreateAsyncScope())
        {
            var services = setup.ServiceProvider;
            var actor = UseAgentActor(services);
            var db = services.GetRequiredService<MemoryDbContext>();
            var principal = actor.UserId!.Value.ToString("D");
            secret.TenantId = actor.TenantId;
            secret.OwnerUserId = actor.UserId;
            secret.CreatedAt = secret.UpdatedAt = now;
            db.Secrets.Add(secret);
            await db.SaveChangesAsync();

            var history = CredentialVersion(secret.Id, 1, now.AddMinutes(-1));
            history.State = SecretVersionState.Retired;
            history.RetiredAt = now;
            db.SecretVersions.AddRange(history, version);
            await db.SaveChangesAsync();
            secret.CurrentVersionId = version.Id;
            if (drift == "grant-expiry")
            {
                var grant = new SecretGrant
                {
                    ProjectId = projectId,
                    TenantId = actor.TenantId,
                    OwnerUserId = actor.UserId,
                    SecretId = secret.Id,
                    PrincipalId = principal,
                    Right = SecretRight.Use,
                    Effect = AuthorizationEffect.Allow,
                    EvidenceRef = "credential-fixture",
                    ExpiresAt = now.AddMinutes(10),
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.SecretGrants.Add(grant);
                secretGrantId = grant.Id;
            }
            else
            {
                var policy = new SecretPolicy
                {
                    ProjectId = projectId,
                    TenantId = actor.TenantId,
                    OwnerUserId = actor.UserId,
                    SecretId = secret.Id,
                    PrincipalId = principal,
                    Right = SecretRight.Use,
                    Effect = AuthorizationEffect.Allow,
                    EvidenceRef = "credential-fixture",
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.SecretPolicies.Add(policy);
                secretPolicyId = policy.Id;
            }
            await db.SaveChangesAsync();

            foundationRequest = new(null, projectId, principal, "secret.use", AuthorizationEffect.Allow,
                "credential-fixture", 0, "Secret", secret.Id.ToString("D"));
            await services.GetRequiredService<IPlatformFoundationStore>().UpsertExplicitGrantAsync(foundationRequest, default);
            foundationGrantId = await db.ProjectExplicitGrants.Where(row => row.ProjectId == projectId).Select(row => row.Id).SingleAsync();
            var workItem = await services.GetRequiredService<IProjectWorkItemService>().CreateAsync(
                new(projectId, "Credential drift fixture", string.Empty, [], [], 50), default);
            workItemId = workItem.Id;
            var prepared = await services.GetRequiredService<IAgentExecutionService>().PrepareAsync(
                Prepare(workItem.Id, projectId, repositoryId, $"prepare-{projectId}") with { ResourceRequirements = [requirement] }, default);
            executionId = prepared.Id;
            await SeedCredentialApprovalAsync(db, actor, prepared, requirement, secret.Revision, now);
        }

        AgentExecutionClaimResult claim;
        var probe = new CredentialVersionReadProbe();
        await using (var worker = environment.GetFactory().Services.CreateAsyncScope())
        {
            var services = worker.ServiceProvider;
            UseAgentActor(services);
            await using var db = new MemoryDbContext(new DbContextOptionsBuilder<MemoryDbContext>(
                services.GetRequiredService<DbContextOptions<MemoryDbContext>>()).AddInterceptors(probe).Options);
            var service = CredentialExecutionService(services, db);
            claim = await service.ClaimNextAsync(Claim(projectId, repositoryId, workerId, $"claim-{projectId}"), default);
            claim.HasExecution.Should().BeTrue();
            claim.Execution!.Status.Should().Be(AgentExecutionStatus.Claimed);
            claim.ResolutionSnapshot!.Items.Should().ContainSingle().Which.ResolvedVersionId.Should().Be(version.Id);
            claim.CredentialCapabilities.Should().ContainSingle().Which.RequirementId.Should().Be(requirement.RequirementId);
            probe.VersionReads.Should().BeGreaterThan(0);

            var heartbeat = await service.HeartbeatAsync(new(executionId, workerId, claim.LeaseToken!, claim.Execution.LeaseVersion,
                300, $"baseline-{projectId}"), default);
            heartbeat.Execution.Status.Should().Be(AgentExecutionStatus.Running);
        }
        var credentialLease = claim.CredentialCapabilities!.Single();
        var leaseVersion = claim.Execution!.LeaseVersion;

        await using (var change = environment.GetFactory().Services.CreateAsyncScope())
        {
            var services = change.ServiceProvider;
            UseAgentActor(services);
            var db = services.GetRequiredService<MemoryDbContext>();
            switch (drift)
            {
                case "grant-expiry":
                    (await db.SecretGrants.Where(x => x.Id == secretGrantId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExpiresAt, now.AddSeconds(-1)))).Should().Be(1);
                    break;
                case "policy-deny":
                    (await db.SecretPolicies.Where(x => x.Id == secretPolicyId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Effect, AuthorizationEffect.Deny))).Should().Be(1);
                    break;
                case "foundation-deny":
                    await services.GetRequiredService<IPlatformFoundationStore>().UpsertExplicitGrantAsync(
                        foundationRequest with { Id = foundationGrantId, ExpectedRevision = 1, Effect = AuthorizationEffect.Deny }, default);
                    break;
                case "version-expiry":
                    (await db.SecretVersions.Where(x => x.Id == version.Id)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExpiresAt, now.AddSeconds(-1)))).Should().Be(1);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(drift));
            }

            var storedSecret = await db.Secrets.AsNoTracking().SingleAsync(row => row.Id == secret.Id);
            storedSecret.State.Should().Be(SecretState.Active);
            storedSecret.CurrentVersionId.Should().Be(version.Id);
            storedSecret.Revision.Should().Be(secret.Revision);
            var lease = await db.SecretLeases.AsNoTracking().SingleAsync(row => row.Id == credentialLease.LeaseId);
            lease.State.Should().Be(SecretLeaseState.Active);
            lease.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);
            lease.AuthorityRevision.Should().Be(secret.Revision);
            var execution = await db.AgentExecutions.AsNoTracking().SingleAsync(row => row.Id == executionId);
            execution.Status.Should().Be(AgentExecutionStatus.Running);
            execution.LeaseVersion.Should().Be(leaseVersion);
            execution.LeaseExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);
        }

        await using (var worker = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseAgentActor(worker.ServiceProvider);
            var service = worker.ServiceProvider.GetRequiredService<IAgentExecutionService>();
            var key = $"drift-{projectId}";
            var result = operation switch
            {
                "heartbeat" => await service.HeartbeatAsync(new(executionId, workerId, claim.LeaseToken!, leaseVersion, 300, key), default),
                "checkpoint" => await service.CheckpointAsync(new(executionId, workerId, claim.LeaseToken!, leaseVersion,
                    "verify", "must be blocked", [], 300, key), default),
                "complete" => await service.CompleteAsync(new(executionId, workerId, claim.LeaseToken!, leaseVersion,
                    "Completed", "must be blocked", ["test:credential-drift"], false, key), default),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };
            result.Outcome.Should().Be("BlockedByResourceAuthority");
            result.Execution.Status.Should().Be(AgentExecutionStatus.Blocked);
            result.Execution.LeaseExpiresAt.Should().BeNull();
            result.Execution.ClaimedByAgentId.Should().BeEmpty();
        }

        await using var verify = environment.GetFactory().Services.CreateAsyncScope();
        UseAgentActor(verify.ServiceProvider);
        var verificationDb = verify.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var persisted = await verificationDb.AgentExecutions.AsNoTracking().SingleAsync(row => row.Id == executionId);
        persisted.Status.Should().Be(AgentExecutionStatus.Blocked);
        persisted.LeaseTokenHash.Should().BeEmpty();
        var events = await verificationDb.AgentExecutionEvents.AsNoTracking().Where(row => row.ExecutionId == executionId)
            .OrderBy(row => row.Sequence).ToArrayAsync();
        events.Select(row => row.EventType).Should().ContainInOrder(AgentExecutionEventType.Heartbeat, AgentExecutionEventType.ResourceResolutionBlocked);
        events.Select(row => row.EventType).Should().NotContain(AgentExecutionEventType.Completed).And.NotContain(AgentExecutionEventType.Checkpoint);
        using var blockedEvent = JsonDocument.Parse(events[^1].PayloadJson);
        blockedEvent.RootElement.GetProperty("phase").GetString().Should().Be(operation);
        (await verificationDb.ProjectWorkItems.AsNoTracking().SingleAsync(row => row.Id == workItemId)).Status.Should().Be(ProjectWorkItemStatus.Pending);
        probe.MaterialReads.Should().Be(0, "credential resolution and revalidation require only version metadata");
    }

    [DockerRequiredFact]
    public async Task Queue_with_2001_items_should_apply_priority_and_capability_filters_with_bounded_claim_latency()
    {
        var projectId = $"agent-scale-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        await using (var setup = environment.GetFactory().Services.CreateAsyncScope())
        {
            var actor = UseAgentActor(setup.ServiceProvider);
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var workItems = Enumerable.Range(0, 2001).Select(index => new ProjectWorkItem
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = projectId,
                Title = $"Scale item {index}",
                Priority = index == 2000 ? 100 : index % 50,
                CreatedAt = now.AddMilliseconds(index),
                UpdatedAt = now
            }).ToArray();
            await db.ProjectWorkItems.AddRangeAsync(workItems);
            var executions = workItems.Select((item, index) => Execution(
                item,
                projectId,
                index == 0 ? now.AddHours(-101) : now,
                index == 2000 ? 100 : index % 50,
                index is 0 or 2000 ? ["gpu"] : [])).ToArray();
            await db.AgentExecutions.AddRangeAsync(executions);
            await db.SaveChangesAsync();
        }

        await using var worker = environment.GetFactory().Services.CreateAsyncScope();
        UseAgentActor(worker.ServiceProvider);
        var stopwatch = Stopwatch.StartNew();
        var result = await worker.ServiceProvider.GetRequiredService<IAgentExecutionService>().ClaimNextAsync(
            Claim(projectId, "repo-scale", "scale-worker", "scale-claim") with { Capabilities = ["gpu"] }, CancellationToken.None);
        stopwatch.Stop();
        result.HasExecution.Should().BeTrue();
        result.Execution!.Priority.Should().Be(0, "bounded aging must prevent an old low-priority item from starving behind fresh high-priority work");
        result.Execution.Package.RequiredCapabilities.Should().ContainSingle().Which.Should().Be("gpu");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        var verifyDb = worker.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var duplicateOwners = await verifyDb.AgentExecutions
            .Where(x => x.ProjectId == projectId && (x.Status == AgentExecutionStatus.Claimed || x.Status == AgentExecutionStatus.Running))
            .GroupBy(x => x.WorkItemId).Where(x => x.Count() > 1).CountAsync();
        duplicateOwners.Should().Be(0);
    }

    private static SecretVersion CredentialVersion(Guid secretId, int number, DateTimeOffset now) => new()
    {
        SecretId = secretId,
        VersionNumber = number,
        KeyId = "fixture-key",
        WrappedDek = new byte[32],
        WrapNonce = new byte[12],
        WrapTag = new byte[16],
        Ciphertext = new byte[4],
        CiphertextNonce = new byte[12],
        CiphertextTag = new byte[16],
        CiphertextSha256 = new string('0', 64),
        PlaintextLength = 4,
        CreatedAt = now,
        ExpiresAt = now.AddMinutes(10)
    };

    private static async Task SeedCredentialApprovalAsync(MemoryDbContext db, ContextHubRequestActor actor,
        AgentExecutionResult execution, AgentExecutionResourceRequirement requirement, long revision, DateTimeOffset now)
    {
        var assertion = new StepUpAssertion
        {
            TenantId = actor.TenantId!.Value,
            ActorUserId = actor.UserId!.Value,
            SessionHash = new string('0', 64),
            NonceHash = new string('1', 64),
            MfaPolicyRevision = "fixture-v1",
            Purpose = "secret:lease:create",
            ResourceType = "Secret",
            ResourceId = requirement.LogicalResourceId.ToString("D"),
            AuthTime = now,
            IssuedAt = now,
            ExpiresAt = now.AddMinutes(10),
            UsedCount = 1,
            State = StepUpAssertionState.Exhausted
        };
        db.StepUpAssertions.Add(assertion);
        await db.SaveChangesAsync();
        db.AgentExecutionResourceApprovals.Add(new()
        {
            ExecutionId = execution.Id,
            RequirementId = requirement.RequirementId,
            Attempt = execution.Attempt,
            ApprovedByUserId = actor.UserId.Value,
            AssertionId = assertion.Id,
            AuthorityRevision = revision,
            PolicyRevision = "secret-policy-v1",
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = assertion.ExpiresAt
        });
        await db.SaveChangesAsync();
    }

    private static AgentExecutionService CredentialExecutionService(IServiceProvider services, MemoryDbContext db)
    {
        var actor = services.GetRequiredService<IRequestActorAccessor>();
        var clock = services.GetRequiredService<IClock>();
        var foundation = new PlatformFoundationStore(db, actor, clock, services.GetRequiredService<IEffectiveRightsEvaluator>());
        var resolver = new AgentExecutionResourceResolver(db, actor, clock, services.GetRequiredService<IManagedFileService>(),
            foundation, services.GetRequiredService<IStepUpAuthenticationService>(), services.GetRequiredService<IOptions<SecretManagementOptions>>());
        return new(db, actor, services.GetRequiredService<ISkillService>(), resolver, services.GetRequiredService<ISecretProtector>(), clock);
    }

    private sealed class CredentialVersionReadProbe : DbCommandInterceptor
    {
        public int VersionReads { get; private set; }
        public int MaterialReads { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("secret_versions", StringComparison.OrdinalIgnoreCase))
            {
                VersionReads++;
                if (Regex.IsMatch(command.CommandText, @"\b(ciphertext|ciphertext_nonce|ciphertext_tag|wrapped_dek|wrap_nonce|wrap_tag)\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    MaterialReads++;
            }
            return ValueTask.FromResult(result);
        }
    }

    private static async Task<bool> WaitForAliasClaimLockOrResolverAsync(
        NpgsqlDataSource dataSource, int firstPid, int secondPid, Task secondResolverEntered,
        CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(15));
        await using var connection = await dataSource.OpenConnectionAsync(bounded.Token);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM pg_locks
                WHERE pid = @second
                  AND locktype = 'advisory'
                  AND NOT granted
                  AND @first = ANY(pg_blocking_pids(pid)));
            """, connection) { CommandTimeout = 5 };
        command.Parameters.AddWithValue("first", firstPid);
        command.Parameters.AddWithValue("second", secondPid);
        while (true)
        {
            if (secondResolverEntered.IsCompleted) return false;
            if (await command.ExecuteScalarAsync(bounded.Token) is true) return true;
            await Task.Delay(TimeSpan.FromMilliseconds(25), bounded.Token);
        }
    }

    private sealed class AliasClaimSchedule
    {
        public TaskCompletionSource<int> FirstBackend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> SecondBackend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstResolverEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondResolverEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PausedAliasClaimResolver(
        IAgentExecutionResourceResolver original, AliasClaimSchedule schedule, bool first) : IAgentExecutionResourceResolver
    {
        public void ValidateRequirements(
            IReadOnlyList<AgentExecutionResourceRequirement>? requirements, SkillExecutionSnapshotResult? skillSnapshot)
            => original.ValidateRequirements(requirements, skillSnapshot);

        public async Task<AgentExecutionResourceResolution> ResolveAsync(
            AgentExecution execution, AgentExecutionPackage package, CancellationToken cancellationToken)
        {
            (first ? schedule.FirstResolverEntered : schedule.SecondResolverEntered).TrySetResult();
            await (first ? schedule.ReleaseFirst : schedule.ReleaseSecond).Task.WaitAsync(cancellationToken);
            return await original.ResolveAsync(execution, package, cancellationToken);
        }

        public Task<AgentExecutionResolutionOutcome> RevalidateAsync(
            AgentExecution execution, AgentExecutionPackage package, CancellationToken cancellationToken)
            => original.RevalidateAsync(execution, package, cancellationToken);

        public Task ApproveAsync(
            AgentExecution execution, AgentExecutionPackage package, AgentExecutionResourceApprovalRequest request,
            CancellationToken cancellationToken)
            => original.ApproveAsync(execution, package, request, cancellationToken);
    }

    private static AgentExecutionPrepareRequest Prepare(Guid workItemId, string projectId, string repositoryId, string key)
        => new(workItemId, projectId, repositoryId, "Implement the authoritative work item", ["tests pass"], ["work-item"],
            ["do not change business lifecycle"], ["read", "write"], ["focused tests", "full regression"], "Codex", [], 50, 3, null, key);

    private static AgentExecutionClaimRequest Claim(string projectId, string repositoryId, string worker, string key)
        => new(projectId, repositoryId, worker, "Codex", [], 300, key);

    private static async Task<SkillImportResult> ImportAndPublishSkillAsync(ISkillService service)
    {
        var unique = Guid.NewGuid().ToString("N");
        var stableKey = $"agent-exec-{unique}"[..31];
        var name = $"Agent execution integration {unique}";
        var markdown = $"---\nname: {name}\ndescription: Exercise exact AgentExecution runtime pinning\n---\n# Integration\nUse bounded evidence.";
        var preview = new SkillImportPreviewRequest(
            stableKey,
            name,
            "Exercise exact AgentExecution runtime pinning",
            "Use for the AgentExecution integration fixture",
            "1.0.0",
            new PortableSkillBundle([new PortableSkillFile("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes(markdown)))]),
            SkillSourceKind.Repository,
            $"https://example.test/{stableKey}",
            "commit-1",
            "MIT",
            ["agent-execution"],
            [],
            ["tests"],
            RequiredTools: ["git"],
            AllowedActions: [],
            TrustLevel: SkillTrustLevel.SourceVerified);
        var imported = await service.ImportAsync(new(preview, $"import-{unique}"), CancellationToken.None);
        await service.PublishAsync(new(imported.Version.Id, imported.Version.ContentHash, false, $"publish-{unique}"), CancellationToken.None);
        var current = await service.GetAsync(imported.Skill.Id, CancellationToken.None);
        return imported with { Skill = current!, Version = current!.Versions.Single(item => item.Id == imported.Version.Id) };
    }

    private async Task<(Guid WorkItemId, Guid SkillVersionId)> PreparePinnedSkillExecutionAsync(
        string projectId,
        string repositoryId,
        Guid executionId,
        string title)
    {
        await using var setup = environment.GetFactory().Services.CreateAsyncScope();
        UseAgentActor(setup.ServiceProvider);
        var workItem = await setup.ServiceProvider.GetRequiredService<IProjectWorkItemService>().CreateAsync(new(
            projectId,
            title,
            "AgentExecution Skill policy-drift fixture",
            ["agent-execution", "skills"],
            ["non-Continue revalidation blocks execution"],
            90), CancellationToken.None);

        var skills = setup.ServiceProvider.GetRequiredService<ISkillService>();
        var imported = await ImportAndPublishSkillAsync(skills);
        await skills.ReindexAsync(new(
            "skill-search-v1",
            "deterministic",
            "1",
            0m,
            true,
            true,
            $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);
        var search = await skills.SearchForExecutionAsync(new(
            executionId,
            workItem.Id,
            projectId,
            repositoryId,
            "Codex",
            "Use the exact AgentExecution integration fixture Skill",
            ["agent", "execution", "integration"],
            ["agent-execution"],
            [],
            ["git"],
            [],
            [],
            new SkillSearchPolicy(TopN: 5, Threshold: 0m, MaxSearchRounds: 2, MaxSelectedSkills: 2),
            $"search-{Guid.NewGuid():N}",
            ExplicitSkillVersionId: imported.Version.Id), CancellationToken.None);
        var selected = await skills.SelectAsync(new(
            search.ResolutionId,
            [imported.Version.Id],
            "Exact runtime policy-drift fixture",
            $"select-{Guid.NewGuid():N}"), CancellationToken.None);
        selected.PinnedVersions.Should().ContainSingle(item => item.SkillVersionId == imported.Version.Id);

        var prepared = await setup.ServiceProvider.GetRequiredService<IAgentExecutionService>().PrepareAsync(
            Prepare(workItem.Id, projectId, repositoryId, $"prepare-{Guid.NewGuid():N}") with
            {
                ExecutionId = executionId,
                SkillResolutionId = search.ResolutionId,
                AllowedActions = []
            },
            CancellationToken.None);
        prepared.Package.SkillSnapshot.Should().NotBeNull();
        return (workItem.Id, imported.Version.Id);
    }

    private static AgentExecution Execution(ProjectWorkItem workItem, string projectId, DateTimeOffset now, int priority, string[] capabilities)
    {
        var id = Guid.NewGuid();
        var package = new AgentExecutionPackage(AgentExecutionContract.Version, id, workItem.Id, projectId, "repo-scale", "scale", [], [], [], [], [], "Codex", capabilities, AgentExecutionContract.Version, null);
        var packageJson = JsonSerializer.Serialize(package, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return new AgentExecution
        {
            Id = id,
            TenantId = workItem.TenantId,
            OwnerUserId = workItem.OwnerUserId,
            WorkItemId = workItem.Id,
            ProjectId = projectId,
            RepositoryId = "repo-scale",
            AgentType = "Codex",
            RequiredCapabilitiesJson = JsonSerializer.Serialize(capabilities),
            AllowedActionsJson = "[]",
            PackageJson = packageJson,
            PackageHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(packageJson))).ToLowerInvariant(),
            PackageContextVersion = AgentExecutionContract.Version,
            Priority = priority,
            EligibleAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static ContextHubRequestActor UseAgentActor(IServiceProvider services)
    {
        var db = services.GetRequiredService<MemoryDbContext>();
        var user = db.TenantUsers.Include(x => x.Tenant).Single(x => x.Username == "contract-test-admin");
        var actor = new ContextHubRequestActor(user.TenantId, user.Id, user.Username, user.Role,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SkillsExecute,
             SecurityScopes.SkillsRead, SecurityScopes.SkillsManage, SecurityScopes.SkillsPublish,
             SecurityScopes.SkillsSecurity, SecurityScopes.SkillsBind, SecurityScopes.SkillsReindex,
             SecurityScopes.AgentExecutionsRead, SecurityScopes.AgentExecutionsClaim, SecurityScopes.AgentExecutionsWrite, SecurityScopes.AgentExecutionsManage],
            [], true);
        services.GetRequiredService<IRequestActorAccessor>().Current = actor;
        return actor;
    }
}
