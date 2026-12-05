using System.Data.Common;
using System.Net.Http.Json;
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

public sealed class PlatformProjectionRecoveryTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Operations_reports_uncovered_authority_after_first_failure_until_the_same_run_recovers()
    {
        var factory = environment.GetFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking().SingleAsync(item => item.Username == "contract-test-admin");
        var project = Project();
        var clock = new TestClock();
        var events = await SeedAsync(project, 3, owner.TenantId);
        await SeedAsync(project, 1, Guid.NewGuid());
        using var client = factory.CreateClient();
        var path = "/api/dashboard/operations?projectId=" + project.ToUpperInvariant();

        var before = (await client.GetFromJsonAsync<DashboardOperationsResult>(path))!;
        before.Authority.EventCount.Should().Be(3);
        before.Projections.Should().BeEmpty();
        before.ProjectionCoverage.Should().Be(new DashboardProjectionCoverageResult(true, false));

        await using var fault = await MonitoringWriteFailure.CreateAsync(environment, project);
        await Assert.ThrowsAsync<DbUpdateException>(() => RunAsync(project, PlatformBackgroundMode.Incremental, clock, tenantId: owner.TenantId));
        var retried = await RetryRunAsync(project);
        (await db.MonitoringProjectionStates.AsNoTracking().AnyAsync(item => item.ProjectId == project && item.TenantId == owner.TenantId))
            .Should().BeFalse();
        var failed = (await client.GetFromJsonAsync<DashboardOperationsResult>(path))!;
        failed.Authority.EventCount.Should().Be(3);
        failed.Projections.Should().BeEmpty();
        failed.ProjectionCoverage.Should().Be(new DashboardProjectionCoverageResult(true, false));
        failed.IncrementalRuns.Should().ContainSingle().Which.Should().Match<DashboardBackgroundRunResult>(
            item => item.RunId == retried.Id && item.Status == PlatformBackgroundRunStatus.RetryScheduled && !item.CoverageComplete);

        await fault.RemoveAsync();
        clock.UtcNow = retried.EligibleAt.AddSeconds(1);
        var partial = await RunAsync(project, PlatformBackgroundMode.Incremental, clock, tenantId: owner.TenantId);
        partial.Status.Should().Be(PlatformBackgroundRunStatus.Running);
        var inProgress = (await client.GetFromJsonAsync<DashboardOperationsResult>(path))!;
        inProgress.ProjectionCoverage.Should().Be(new DashboardProjectionCoverageResult(false, false));
        inProgress.Projections.Should().ContainSingle().Which.Lag.Should().BePositive();

        var settled = await RunAsync(project, PlatformBackgroundMode.Incremental, clock, tenantId: owner.TenantId);
        settled.RunId.Should().Be(retried.Id);
        settled.Status.Should().Be(PlatformBackgroundRunStatus.Completed);
        var recovered = (await client.GetFromJsonAsync<DashboardOperationsResult>(path))!;
        recovered.ProjectionCoverage.Should().Be(new DashboardProjectionCoverageResult(false, false));
        var state = recovered.Projections.Should().ContainSingle().Subject;
        state.Cursor.Should().Be(events.Max(item => item.Sequence));
        state.Lag.Should().Be(0);
        state.IsStale.Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Operations_marks_coverage_truncated_only_when_the_selected_scope_exceeds_the_projection_page()
    {
        var factory = environment.GetFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking().SingleAsync(item => item.Username == "contract-test-admin");
        var project = Project();
        var now = DateTimeOffset.UtcNow;
        db.MonitoringProjectionStates.AddRange(Enumerable.Range(0, 101).Select(index => new MonitoringProjectionState
        {
            ProjectionName = PlatformProjectionContract.ProjectionName,
            TenantScopeKey = owner.TenantId.ToString("D"),
            TenantId = owner.TenantId,
            ProjectId = $"{project}-{index}",
            LastSuccessAt = now,
            UpdatedAt = now
        }));
        await db.SaveChangesAsync();

        using var client = factory.CreateClient();
        var all = (await client.GetFromJsonAsync<DashboardOperationsResult>("/api/dashboard/operations"))!;
        all.Projections.Should().HaveCount(100);
        all.ProjectionCoverage.Should().NotBeNull().And.Match<DashboardProjectionCoverageResult>(coverage => coverage.IsTruncated && !coverage.IsComplete);

        var selected = (await client.GetFromJsonAsync<DashboardOperationsResult>("/api/dashboard/operations?projectId=" + project + "-0"))!;
        selected.Projections.Should().ContainSingle().Which.ProjectId.Should().Be(project + "-0");
        selected.ProjectionCoverage.Should().Be(new DashboardProjectionCoverageResult(false, false));
    }

    [DockerRequiredTheory]
    [InlineData(PlatformBackgroundMode.Incremental, false)]
    [InlineData(PlatformBackgroundMode.Incremental, true)]
    [InlineData(PlatformBackgroundMode.Full, false)]
    [InlineData(PlatformBackgroundMode.Full, true)]
    public async Task First_failed_transaction_should_persist_the_scope_boundary_and_resume_all_events(PlatformBackgroundMode mode, bool existingState)
    {
        var project = Project();
        var clock = new TestClock();
        long previousCursor = 0;
        long previousGeneration = 0;
        if (existingState)
        {
            await SeedAsync(project, 1);
            var previous = await RunAsync(project, PlatformBackgroundMode.Full, clock);
            previous.Status.Should().Be(PlatformBackgroundRunStatus.Completed);
            previousCursor = previous.Cursor;
            previousGeneration = previous.Generation;
        }
        var events = await SeedAsync(project, 3);
        await using var fault = await MonitoringWriteFailure.CreateAsync(environment, project);
        await Assert.ThrowsAsync<DbUpdateException>(() => RunAsync(project, mode, clock));
        var failed = await RetryRunAsync(project);
        failed.Status.Should().Be(PlatformBackgroundRunStatus.RetryScheduled);
        failed.AuthoritySequenceBoundary.Should().Be(events.Max(x => x.Sequence));
        failed.Cursor.Should().Be(mode == PlatformBackgroundMode.Incremental ? previousCursor : 0);
        failed.Generation.Should().Be(mode == PlatformBackgroundMode.Full ? previousGeneration + 1 : previousGeneration);
        failed.ExpectedCount.Should().Be(mode == PlatformBackgroundMode.Full && existingState ? 4 : 3);
        failed.ScannedCount.Should().Be(0);
        failed.CoverageComplete.Should().BeFalse();
        (await CountsAsync(project)).Should().Be((existingState ? 4L : 3L, existingState ? 1L : 0L, existingState ? 1L : 0L));
        await fault.RemoveAsync();
        clock.UtcNow = failed.EligibleAt.AddSeconds(1);
        PlatformProjectionRunResult result;
        var passes = 0;
        do
        {
            result = await RunAsync(project, mode, clock);
            result.RunId.Should().Be(failed.Id);
            result.AuthoritySequenceBoundary.Should().Be(failed.AuthoritySequenceBoundary);
            passes++;
        } while (result.Status == PlatformBackgroundRunStatus.Running && passes < 4);
        result.Status.Should().Be(PlatformBackgroundRunStatus.Completed);
        result.Scanned.Should().Be(failed.ExpectedCount);
        result.CoverageComplete.Should().BeTrue();
        var count = existingState ? 4L : 3L;
        (await CountsAsync(project)).Should().Be((count, count, count));
    }

    [DockerRequiredTheory]
    [InlineData(PlatformBackgroundMode.Incremental)]
    [InlineData(PlatformBackgroundMode.Full)]
    public async Task Failure_after_checkpoint_should_preserve_original_boundary_cursor_and_generation(PlatformBackgroundMode mode)
    {
        var project = Project();
        var clock = new TestClock();
        await SeedAsync(project, 5);
        var first = await RunAsync(project, mode, clock);
        first.Status.Should().Be(PlatformBackgroundRunStatus.Running);
        first.Scanned.Should().Be(2);
        await using var fault = await MonitoringWriteFailure.CreateAsync(environment, project);
        await Assert.ThrowsAsync<DbUpdateException>(() => RunAsync(project, mode, clock));
        var failed = await RetryRunAsync(project);
        failed.Id.Should().Be(first.RunId);
        failed.Cursor.Should().Be(first.Cursor);
        failed.AuthoritySequenceBoundary.Should().Be(first.AuthoritySequenceBoundary);
        failed.Generation.Should().Be(first.Generation);
        failed.ExpectedCount.Should().Be(5);
        failed.ScannedCount.Should().Be(2);
        failed.OwnerId.Should().BeEmpty();
        failed.LeaseTokenHash.Should().BeEmpty();
        var deferred = await RunAsync(project, mode, clock);
        deferred.Status.Should().Be(PlatformBackgroundRunStatus.RetryScheduled);
        deferred.Cursor.Should().Be(first.Cursor);
        await SeedAsync(project, 1);
        await fault.RemoveAsync();
        clock.UtcNow = failed.EligibleAt.AddSeconds(1);
        var resumed = await RunAsync(project, mode, clock);
        resumed.RunId.Should().Be(first.RunId);
        resumed.Scanned.Should().Be(4);
        var final = await RunAsync(project, mode, clock);
        final.Status.Should().Be(PlatformBackgroundRunStatus.Completed);
        final.AuthoritySequenceBoundary.Should().Be(first.AuthoritySequenceBoundary, "new events must not change a persisted checkpoint boundary");
        final.Scanned.Should().Be(5);
        (await CountsAsync(project)).Should().Be((6L, 5L, 5L));
        var next = await RunAsync(project, PlatformBackgroundMode.Incremental, clock);
        next.Status.Should().Be(PlatformBackgroundRunStatus.Completed);
        (await CountsAsync(project)).Should().Be((6L, 6L, 6L));
    }

    [DockerRequiredTheory]
    [InlineData(PlatformBackgroundMode.Incremental)]
    [InlineData(PlatformBackgroundMode.Full)]
    public async Task Replacement_worker_should_resume_the_durable_checkpoint_after_lease_expiry(PlatformBackgroundMode mode)
    {
        const string startingOwner = "projection-before-restart";
        const string replacementOwner = "projection-after-restart";
        var project = Project();
        var clock = new TestClock();
        var events = (await SeedAsync(project, 5)).OrderBy(item => item.Sequence).ToArray();

        // Each call disposes its database scope. The only checkpoint available to the
        // replacement worker is the one committed by the starting worker.
        var first = await RunAsync(project, mode, clock, startingOwner);
        first.Status.Should().Be(PlatformBackgroundRunStatus.Running);
        first.Cursor.Should().Be(events[1].Sequence);
        first.AuthoritySequenceBoundary.Should().Be(events[^1].Sequence);
        first.Scanned.Should().Be(2);
        first.CoverageComplete.Should().BeFalse();
        var later = (await SeedAsync(project, 1)).Single();
        later.Sequence.Should().BeGreaterThan(first.AuthoritySequenceBoundary);

        await using var verification = environment.GetFactory().Services.CreateAsyncScope();
        var db = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var checkpoint = await db.PlatformBackgroundRuns.AsNoTracking().SingleAsync(run => run.ProjectId == project);
        var priorAuditCount = await db.PlatformBackgroundEvents.CountAsync(item => item.RunId == checkpoint.Id);
        var leaseExpiry = checkpoint.LeaseExpiresAt!.Value;
        clock.UtcNow = leaseExpiry.AddSeconds(-1);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => RunAsync(project, mode, clock, replacementOwner));
        var denied = await db.PlatformBackgroundRuns.AsNoTracking().SingleAsync(run => run.ProjectId == project);
        denied.Id.Should().Be(checkpoint.Id);
        denied.Cursor.Should().Be(checkpoint.Cursor);
        denied.OwnerId.Should().Be(startingOwner);
        denied.LeaseVersion.Should().Be(checkpoint.LeaseVersion);
        denied.LeaseTokenHash.Should().Be(checkpoint.LeaseTokenHash);
        (await db.PlatformBackgroundEvents.CountAsync(item => item.RunId == checkpoint.Id)).Should().Be(priorAuditCount);
        (await CountsAsync(project)).Should().Be((6L, 2L, 2L));

        clock.UtcNow = leaseExpiry.AddSeconds(1);
        var resumed = await RunAsync(project, mode, clock, replacementOwner);
        resumed.Status.Should().Be(PlatformBackgroundRunStatus.Running);
        resumed.RunId.Should().Be(first.RunId);
        resumed.Generation.Should().Be(first.Generation);
        resumed.AuthoritySequenceBoundary.Should().Be(first.AuthoritySequenceBoundary);
        resumed.Cursor.Should().Be(events[3].Sequence);
        resumed.Scanned.Should().Be(4);
        resumed.LeaseVersion.Should().Be(first.LeaseVersion + 1);
        var reclaimed = await db.PlatformBackgroundRuns.AsNoTracking().SingleAsync(run => run.ProjectId == project);
        reclaimed.OwnerId.Should().Be(replacementOwner);
        reclaimed.LeaseTokenHash.Should().NotBe(checkpoint.LeaseTokenHash);

        var completed = await RunAsync(project, mode, clock, replacementOwner);
        completed.RunId.Should().Be(first.RunId);
        completed.Status.Should().Be(PlatformBackgroundRunStatus.Completed);
        completed.AuthoritySequenceBoundary.Should().Be(first.AuthoritySequenceBoundary);
        completed.Scanned.Should().Be(5);
        completed.CoverageComplete.Should().BeTrue();
        var eventIds = events.Select(item => item.Id).Append(later.Id).ToArray();
        var deliveries = await db.PlatformOutboxDeliveries.AsNoTracking()
            .Where(item => eventIds.Contains(item.OutboxEventId) && item.Consumer == PlatformProjectionContract.ProjectionName)
            .ToArrayAsync();
        deliveries.Select(item => item.OutboxEventId).Should().BeEquivalentTo(events.Select(item => item.Id));
        deliveries.Should().OnlyContain(item => item.Attempt == 1 && item.Status == PlatformOutboxDeliveryStatus.Delivered);
        (await CountsAsync(project)).Should().Be((6L, 5L, 5L));
    }

    [DockerRequiredFact]
    public async Task Failure_recording_must_not_release_a_replacement_workers_checkpoint()
    {
        await VerifyReplacementAsync(existingCheckpoint: false, completeReplacement: false);
    }

    [DockerRequiredFact]
    public async Task Failure_recording_must_not_release_a_reclaimed_checkpoint()
    {
        await VerifyReplacementAsync(existingCheckpoint: true, completeReplacement: false);
    }

    [DockerRequiredFact]
    public async Task Failure_recording_must_not_recreate_a_run_after_a_replacement_completes()
    {
        await VerifyReplacementAsync(existingCheckpoint: false, completeReplacement: true);
    }

    private async Task VerifyReplacementAsync(bool existingCheckpoint, bool completeReplacement)
    {
        const string originalOwner = "failed-projection-worker";
        const string replacementOwner = "replacement-projection-worker";
        const PlatformBackgroundMode mode = PlatformBackgroundMode.Incremental;
        var project = Project();
        var clock = new TestClock();
        var eventCount = completeReplacement ? 2 : 5;
        await SeedAsync(project, eventCount);
        if (existingCheckpoint)
        {
            var first = await RunAsync(project, mode, clock, originalOwner);
            first.Status.Should().Be(PlatformBackgroundRunStatus.Running);
        }

        await using var fault = await MonitoringWriteFailure.CreateAsync(environment, project);
        var gate = new FailureTransactionGate();
        var source = environment.GetFactory().Services.GetRequiredService<NpgsqlDataSource>();
        await using var failedDb = new MemoryDbContext(new DbContextOptionsBuilder<MemoryDbContext>()
            .UseNpgsql(source, options => options.UseVector()).AddInterceptors(gate).Options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var failed = new PlatformProjectionService(failedDb, clock)
            .RunAsync(new(null, project, mode, originalOwner, BatchSize: 2), timeout.Token);

        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var checkpoint = db.PlatformBackgroundRuns.AsNoTracking().Where(item => item.ProjectId == project);
        PlatformProjectionRunResult replacement;
        PlatformBackgroundRun committed;
        Guid[] auditIds;
        try
        {
            await gate.Entered.Task.WaitAsync(timeout.Token);
            await fault.RemoveAsync();
            clock.UtcNow = clock.UtcNow.AddSeconds(121);
            replacement = await RunAsync(project, mode, clock, replacementOwner);
            committed = await checkpoint.SingleAsync(timeout.Token);
            auditIds = await AuditIdsAsync(committed.Id, db, timeout.Token);
        }
        finally
        {
            gate.Release.TrySetResult();
            await Assert.ThrowsAsync<DbUpdateException>(async () => await failed);
        }

        var after = await checkpoint.SingleAsync(timeout.Token);
        after.Should().BeEquivalentTo(committed, options => options.Excluding(item => item.Events));
        (await AuditIdsAsync(committed.Id, db, timeout.Token)).Should().Equal(auditIds);
        (await CountsAsync(project)).Should().Be((eventCount, replacement.Scanned, replacement.Scanned));
        if (!completeReplacement)
        {
            await new PlatformProjectionService(db, clock)
                .ValidateLeaseAsync(replacement.RunId, replacementOwner, replacement.LeaseToken, replacement.LeaseVersion, timeout.Token);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => RunAsync(project, mode, clock, originalOwner));
            var resumed = await RunAsync(project, mode, clock, replacementOwner);
            resumed.RunId.Should().Be(replacement.RunId);
            resumed.AuthoritySequenceBoundary.Should().Be(replacement.AuthoritySequenceBoundary);
        }
    }

    private static Task<Guid[]> AuditIdsAsync(Guid runId, MemoryDbContext db, CancellationToken cancellationToken) =>
        db.PlatformBackgroundEvents.Where(item => item.RunId == runId).OrderBy(item => item.Sequence)
            .Select(item => item.Id).ToArrayAsync(cancellationToken);

    [DockerRequiredFact]
    public async Task Repeated_first_run_failures_should_retain_boundary_until_dead_letter_without_losing_authority()
    {
        var project = Project();
        var clock = new TestClock();
        var events = await SeedAsync(project, 3);
        await using var fault = await MonitoringWriteFailure.CreateAsync(environment, project);
        PlatformBackgroundRun? previous = null;
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => RunAsync(project, PlatformBackgroundMode.Incremental, clock));
            await using var scope = environment.GetFactory().Services.CreateAsyncScope();
            var current = await scope.ServiceProvider.GetRequiredService<MemoryDbContext>().PlatformBackgroundRuns.AsNoTracking().SingleAsync(x => x.ProjectId == project);
            if (previous is not null) current.Id.Should().Be(previous.Id);
            current.Attempt.Should().Be(attempt);
            current.AuthoritySequenceBoundary.Should().Be(events.Max(x => x.Sequence));
            current.ExpectedCount.Should().Be(3);
            current.Cursor.Should().Be(0);
            current.CoverageComplete.Should().BeFalse();
            current.Status.Should().Be(attempt == 5 ? PlatformBackgroundRunStatus.DeadLetter : PlatformBackgroundRunStatus.RetryScheduled);
            previous = current;
            clock.UtcNow = current.EligibleAt.AddSeconds(1);
        }
        previous!.LeaseTokenHash.Should().BeEmpty();
        (await CountsAsync(project)).Should().Be((3L, 0L, 0L));
    }

    private static string Project() => $"projection-recovery-{Guid.NewGuid():N}";

    private async Task<PlatformProjectionRunResult> RunAsync(
        string project, PlatformBackgroundMode mode, TestClock clock, string ownerId = "recovery-test-owner", Guid? tenantId = null)
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var service = new PlatformProjectionService(scope.ServiceProvider.GetRequiredService<MemoryDbContext>(), clock);
        return await service.RunAsync(new(tenantId, project, mode, ownerId, BatchSize: 2), CancellationToken.None);
    }

    private async Task<AuthorityOutboxEvent[]> SeedAsync(string project, int count, Guid? tenantId = null)
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var events = Enumerable.Range(0, count).Select(_ => new AuthorityOutboxEvent
        {
            TenantId = tenantId,
            ProjectId = project,
            Category = "Connections",
            AggregateType = "RecoveryFixture",
            AggregateId = Guid.NewGuid().ToString("N"),
            EventType = "Added",
            AuthorityRevision = 1,
            SecurityCritical = true,
            PayloadJson = "{}",
            OccurredAt = DateTimeOffset.UtcNow
        }).ToArray();
        db.AuthorityOutboxEvents.AddRange(events);
        await db.SaveChangesAsync();
        return events;
    }

    private async Task<PlatformBackgroundRun> RetryRunAsync(string project)
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MemoryDbContext>().PlatformBackgroundRuns.AsNoTracking()
            .SingleAsync(x => x.ProjectId == project && x.Status == PlatformBackgroundRunStatus.RetryScheduled);
    }

    private async Task<(long Authority, long Projection, long Delivery)> CountsAsync(string project)
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var events = db.AuthorityOutboxEvents.Where(x => x.ProjectId == project);
        return (await events.LongCountAsync(), await db.MonitoringActivityProjections.LongCountAsync(x => x.ProjectId == project),
            await db.PlatformOutboxDeliveries.LongCountAsync(x => events.Any(e => e.Id == x.OutboxEventId)));
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
    }

    private sealed class FailureTransactionGate : DbTransactionInterceptor
    {
        private int transactionCount;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref transactionCount) == 2)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class DockerRequiredTheoryAttribute : TheoryAttribute
    {
        public DockerRequiredTheoryAttribute()
        {
            if (!DockerTestGate.Current.IsAvailable) Skip = DockerTestGate.Current.Reason;
        }
    }

    private sealed class MonitoringWriteFailure(NpgsqlDataSource source, string name) : IAsyncDisposable
    {
        public static async Task<MonitoringWriteFailure> CreateAsync(ContainerTestEnvironment environment, string project)
        {
            var source = environment.GetFactory().Services.GetRequiredService<NpgsqlDataSource>();
            var name = $"test_projection_failure_{Guid.NewGuid():N}";
            // All identifiers and project IDs are generated test values; only this fixture's rows fail.
            await using var command = source.CreateCommand($$"""
                CREATE FUNCTION monitoring.{{name}}() RETURNS trigger LANGUAGE plpgsql AS $body$
                BEGIN
                    IF NEW.project_id = '{{project}}' THEN RAISE EXCEPTION 'Synthetic monitoring write failure'; END IF;
                    RETURN NEW;
                END $body$;
                CREATE TRIGGER {{name}} BEFORE INSERT OR UPDATE ON monitoring.activity_projections
                FOR EACH ROW EXECUTE FUNCTION monitoring.{{name}}();
                """);
            await command.ExecuteNonQueryAsync();
            return new(source, name);
        }

        public async Task RemoveAsync()
        {
            await using var command = source.CreateCommand($"DROP TRIGGER IF EXISTS {name} ON monitoring.activity_projections; DROP FUNCTION IF EXISTS monitoring.{name}();");
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync() => await RemoveAsync();
    }
}
