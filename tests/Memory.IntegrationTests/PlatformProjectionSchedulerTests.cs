using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class PlatformProjectionSchedulerTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredTheory]
    [InlineData(false, 25, PlatformBackgroundMode.Full)]
    [InlineData(true, 25, PlatformBackgroundMode.Full)]
    [InlineData(true, 1, PlatformBackgroundMode.Incremental)]
    public async Task Recent_incremental_success_should_not_reset_the_full_reconciliation_clock(
        bool previousFull, int hoursSinceReconciliation, PlatformBackgroundMode expectedMode)
    {
        var project = $"scheduler-{Guid.NewGuid():N}";
        Guid previousRunId;
        await using (var setup = environment.GetFactory().Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            db.AuthorityOutboxEvents.Add(Event(project));
            await db.SaveChangesAsync();
            var previous = await setup.ServiceProvider.GetRequiredService<IPlatformProjectionService>().RunAsync(
                new(null, project, previousFull ? PlatformBackgroundMode.Full : PlatformBackgroundMode.Incremental, "scheduler-test"),
                CancellationToken.None);
            previous.Status.Should().Be(PlatformBackgroundRunStatus.Completed);
            previousRunId = previous.RunId;
            var history = await db.PlatformBackgroundRuns.SingleAsync(run => run.Id == previousRunId);
            history.CompletedAt = DateTimeOffset.UtcNow.AddHours(-hoursSinceReconciliation);
            var state = await db.MonitoringProjectionStates.SingleAsync(item => item.ProjectId == project);
            // Simulate an upgrade from a state written before the anchor was persisted.
            state.ReconciliationAnchorAt = null;
            state.LastSuccessAt.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(-1));
            if (expectedMode == PlatformBackgroundMode.Incremental)
                db.AuthorityOutboxEvents.Add(Event(project));
            await db.SaveChangesAsync();
        }

        var scheduled = await RunScheduledPassAsync(project, previousRunId);
        scheduled.Mode.Should().Be(expectedMode);
        scheduled.Status.Should().Be(PlatformBackgroundRunStatus.Completed);
        scheduled.CoverageComplete.Should().BeTrue();
    }

    [DockerRequiredFact]
    public async Task Idle_projection_preserves_the_run_history_and_processes_later_work()
    {
        var project = $"scheduler-idle-{Guid.NewGuid():N}";
        var request = new PlatformProjectionRunRequest(null, project, PlatformBackgroundMode.Incremental, "scheduler-idle");
        var services = environment.GetFactory().Services;
        Guid firstRunId;
        DateTimeOffset? anchor;
        await using (var initial = services.CreateAsyncScope())
        {
            var db = initial.ServiceProvider.GetRequiredService<MemoryDbContext>();
            db.AuthorityOutboxEvents.Add(Event(project));
            await db.SaveChangesAsync();

            var result = await initial.ServiceProvider.GetRequiredService<IPlatformProjectionService>()
                .TryRunScheduledAsync(request, CancellationToken.None);
            result.Should().NotBeNull();
            firstRunId = result!.RunId;
            result.Scanned.Should().Be(1);
            anchor = (await db.MonitoringProjectionStates.AsNoTracking().SingleAsync(state => state.ProjectId == project)).ReconciliationAnchorAt;
            anchor.Should().NotBeNull();
        }

        await using (var idle = services.CreateAsyncScope())
        {
            var service = idle.ServiceProvider.GetRequiredService<IPlatformProjectionService>();
            (await service.TryRunScheduledAsync(request, CancellationToken.None)).Should().BeNull();
            var db = idle.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var runs = await db.PlatformBackgroundRuns.Where(run => run.ProjectId == project).Select(run => run.Id).ToArrayAsync();
            runs.Should().Equal(firstRunId);
            var state = await db.MonitoringProjectionStates.SingleAsync(item => item.ProjectId == project);
            state.ReconciliationAnchorAt.Should().Be(anchor);
            state.IncrementalRunRevision.Should().Be(1);
            db.AuthorityOutboxEvents.Add(Event(project));
            await db.SaveChangesAsync();
        }

        var next = await RunScheduledPassAsync(project, firstRunId);
        next.Mode.Should().Be(PlatformBackgroundMode.Incremental);
        next.ScannedCount.Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Scheduled_full_should_restore_a_late_committed_lower_sequence_despite_recent_incremental_success()
    {
        var project = $"scheduler-late-{Guid.NewGuid():N}";
        await using var earlierScope = environment.GetFactory().Services.CreateAsyncScope();
        var earlierDb = earlierScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        await using var transaction = await earlierDb.Database.BeginTransactionAsync();
        var earlier = Event(project);
        earlierDb.AuthorityOutboxEvents.Add(earlier);
        await earlierDb.SaveChangesAsync();
        Guid previousRunId;
        await using (var laterScope = environment.GetFactory().Services.CreateAsyncScope())
        {
            var db = laterScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var later = Event(project);
            db.AuthorityOutboxEvents.Add(later);
            await db.SaveChangesAsync();
            later.Sequence.Should().BeGreaterThan(earlier.Sequence);
            var previous = await laterScope.ServiceProvider.GetRequiredService<IPlatformProjectionService>().RunAsync(
                new(null, project, PlatformBackgroundMode.Incremental, "scheduler-test"), CancellationToken.None);
            previousRunId = previous.RunId;
            previous.CoverageComplete.Should().BeTrue();
            var history = await db.PlatformBackgroundRuns.SingleAsync(run => run.Id == previousRunId);
            history.CompletedAt = DateTimeOffset.UtcNow.AddHours(-25);
            var state = await db.MonitoringProjectionStates.SingleAsync(item => item.ProjectId == project);
            state.ReconciliationAnchorAt = history.CompletedAt;
            await db.SaveChangesAsync();
        }
        await transaction.CommitAsync();

        await using (var check = environment.GetFactory().Services.CreateAsyncScope())
        {
            var db = check.ServiceProvider.GetRequiredService<MemoryDbContext>();
            (await db.AuthorityOutboxEvents.CountAsync(item => item.ProjectId == project)).Should().Be(2);
            (await db.MonitoringActivityProjections.CountAsync(item => item.ProjectId == project)).Should().Be(1);
        }

        var scheduled = await RunScheduledPassAsync(project, previousRunId);
        scheduled.Mode.Should().Be(PlatformBackgroundMode.Full);
        scheduled.ScannedCount.Should().Be(2);
        await using var verification = environment.GetFactory().Services.CreateAsyncScope();
        var verificationDb = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var events = await verificationDb.AuthorityOutboxEvents.Where(item => item.ProjectId == project).Select(item => item.Id).ToArrayAsync();
        (await verificationDb.MonitoringActivityProjections.CountAsync(item => item.ProjectId == project)).Should().Be(2);
        (await verificationDb.PlatformOutboxDeliveries.CountAsync(item => events.Contains(item.OutboxEventId))).Should().Be(2);
    }

    [DockerRequiredFact]
    public async Task Scheduled_pass_dispatches_equivalent_project_spellings_once_per_tenant()
    {
        var fixtureId = Guid.NewGuid().ToString("N");
        var tenant = Guid.NewGuid();
        var otherTenant = Guid.NewGuid();
        var first = Event($"Scheduler-Alias-{fixtureId}-µ", tenant);
        var alias = Event($"scheduler-alias-{fixtureId}-Μ", tenant);
        var otherTenantEvent = Event(alias.ProjectId, otherTenant);
        // PostgreSQL orders the system scope after tenant scopes, so its completed run marks
        // the end of this poll for both fixture tenants.
        var sentinel = Event($"scheduler-final-{fixtureId}");
        var services = environment.GetFactory().Services;
        string expectedSpelling;
        await using (var setup = services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            db.AuthorityOutboxEvents.AddRange(first, alias, otherTenantEvent, sentinel);
            await db.SaveChangesAsync();
            expectedSpelling = await db.AuthorityOutboxEvents
                .Where(item => item.TenantId == tenant)
                .OrderBy(item => item.ProjectId)
                .Select(item => item.ProjectId)
                .FirstAsync();
        }

        await RunScheduledPassAsync(sentinel.ProjectId, Guid.Empty);

        await using var verification = services.CreateAsyncScope();
        var verificationDb = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var runs = await verificationDb.PlatformBackgroundRuns.AsNoTracking()
            .Where(run => run.TenantId == tenant || run.TenantId == otherTenant)
            .ToArrayAsync();
        var coalescedRun = runs.Should().ContainSingle(run => run.TenantId == tenant).Subject;
        coalescedRun.ProjectId.Should().Be(expectedSpelling);
        coalescedRun.ScannedCount.Should().Be(2);
        coalescedRun.Status.Should().Be(PlatformBackgroundRunStatus.Completed);
        coalescedRun.CoverageComplete.Should().BeTrue();
        var separateRun = runs.Should().ContainSingle(run => run.TenantId == otherTenant).Subject;
        separateRun.ProjectId.Should().Be(otherTenantEvent.ProjectId);
        separateRun.ScannedCount.Should().Be(1);
        separateRun.Status.Should().Be(PlatformBackgroundRunStatus.Completed);
        separateRun.CoverageComplete.Should().BeTrue();

        var expectedEvents = new[] { first, alias, otherTenantEvent };
        var eventIds = expectedEvents.Select(item => item.Id).ToArray();
        var projections = await verificationDb.MonitoringActivityProjections.AsNoTracking()
            .Where(item => eventIds.Contains(item.OutboxEventId))
            .Select(item => new { Id = item.OutboxEventId, item.TenantId, item.ProjectId })
            .ToArrayAsync();
        projections.Should().BeEquivalentTo(expectedEvents.Select(item => new { item.Id, item.TenantId, item.ProjectId }));
        var deliveries = await verificationDb.PlatformOutboxDeliveries.AsNoTracking()
            .Where(item => eventIds.Contains(item.OutboxEventId) && item.Consumer == PlatformProjectionContract.ProjectionName)
            .ToArrayAsync();
        deliveries.Select(item => item.OutboxEventId).Should().BeEquivalentTo(eventIds);
        deliveries.Should().OnlyContain(item => item.Attempt == 1);
    }

    [DockerRequiredFact]
    public async Task Scheduled_pass_does_not_repeat_projects_when_an_earlier_scope_arrives_between_pages()
    {
        var fixtureId = Guid.NewGuid().ToString("N");
        var tenant = Guid.NewGuid();
        var projects = Enumerable.Range(1, 501).Select(index => Event($"scheduler-page-{fixtureId}-{index:D4}", tenant)).ToArray();
        var earlier = Event($"scheduler-page-{fixtureId}-0000", tenant);
        // System scopes sort after tenant scopes, so this receipt identifies the completed pass.
        var sentinel = Event($"scheduler-page-final-{fixtureId}");
        var triggerName = $"test_scheduler_paging_{fixtureId}";
        var services = environment.GetFactory().Services;
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            db.AuthorityOutboxEvents.AddRange(projects);
            db.AuthorityOutboxEvents.Add(sentinel);
            await db.SaveChangesAsync();
        }

        var source = services.GetRequiredService<NpgsqlDataSource>();
        // The first fixture scope is already dispatched from a fetched page when this commit
        // makes the earlier scope visible to the next scope query.
        await using (var install = source.CreateCommand($$"""
            CREATE FUNCTION monitoring.{{triggerName}}() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                IF NEW.outbox_event_id = '{{projects[0].Id:D}}' THEN
                    INSERT INTO audit.authority_outbox_events
                        (id, tenant_id, project_id, category, aggregate_type, aggregate_id, event_type,
                         authority_revision, security_critical, occurred_at)
                    VALUES ('{{earlier.Id:D}}', '{{tenant:D}}', '{{earlier.ProjectId}}', 'Connections', 'SourceConnection',
                            '{{earlier.AggregateId}}', 'Added', 1, true, CURRENT_TIMESTAMP)
                    ON CONFLICT (id) DO NOTHING;
                END IF;
                RETURN NEW;
            END $body$;
            CREATE TRIGGER {{triggerName}} AFTER INSERT ON monitoring.activity_projections
            FOR EACH ROW EXECUTE FUNCTION monitoring.{{triggerName}}();
            """))
            await install.ExecuteNonQueryAsync();

        try
        {
            var finished = await RunScheduledPassAsync(sentinel.ProjectId, Guid.Empty);
            await using var verification = services.CreateAsyncScope();
            var db = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
            (await db.AuthorityOutboxEvents.AnyAsync(item => item.Id == earlier.Id)).Should().BeTrue();
            var dispatched = await db.PlatformBackgroundRuns.AsNoTracking().Where(item => item.TenantId == tenant)
                .Select(item => item.ProjectId).ToArrayAsync();
            dispatched.Should().BeEquivalentTo(projects.Select(item => item.ProjectId));

            await RunScheduledPassAsync(sentinel.ProjectId, finished.Id);
            (await db.PlatformBackgroundRuns.AsNoTracking().CountAsync(item =>
                item.TenantId == tenant && item.ProjectId == earlier.ProjectId && item.Status == PlatformBackgroundRunStatus.Completed))
                .Should().Be(1);
        }
        finally
        {
            await using var remove = source.CreateCommand($"DROP TRIGGER IF EXISTS {triggerName} ON monitoring.activity_projections; DROP FUNCTION IF EXISTS monitoring.{triggerName}();");
            await remove.ExecuteNonQueryAsync();
        }
    }

    [DockerRequiredFact]
    public async Task Scheduled_pass_should_project_later_scope_when_earlier_scope_fails()
    {
        var fixtureId = Guid.NewGuid().ToString("N");
        var failing = Event($"scheduler-a-{fixtureId}");
        var healthy = Event($"scheduler-b-{fixtureId}");
        var triggerName = $"test_scheduler_failure_{fixtureId}";
        var failureMessage = $"Synthetic scheduler failure {fixtureId}";
        var services = environment.GetFactory().Services;
        await using (var setup = services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            db.AuthorityOutboxEvents.AddRange(failing, healthy);
            await db.SaveChangesAsync();
        }

        var source = services.GetRequiredService<NpgsqlDataSource>();
        // The trigger applies only to this fixture's generated project.
        await using (var install = source.CreateCommand($$"""
            CREATE FUNCTION monitoring.{{triggerName}}() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                IF NEW.project_id = '{{failing.ProjectId}}' THEN RAISE EXCEPTION '{{failureMessage}}'; END IF;
                RETURN NEW;
            END $body$;
            CREATE TRIGGER {{triggerName}} BEFORE INSERT ON monitoring.activity_projections
            FOR EACH ROW EXECUTE FUNCTION monitoring.{{triggerName}}();
            """))
            await install.ExecuteNonQueryAsync();

        try
        {
            var logger = new PassFailureObserver(failureMessage);
            var healthyRun = await RunScheduledPassAsync(healthy.ProjectId, Guid.Empty, logger);
            logger.AbortedPass.Should().BeFalse("the later scope must run in the same poll as the failure");
            healthyRun.CoverageComplete.Should().BeTrue();
            healthyRun.ScannedCount.Should().Be(1);
            await using var verification = services.CreateAsyncScope();
            var db = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var failedRun = await db.PlatformBackgroundRuns.AsNoTracking().SingleAsync(run => run.ProjectId == failing.ProjectId);
            failedRun.Status.Should().Be(PlatformBackgroundRunStatus.RetryScheduled);
            failedRun.AuthoritySequenceBoundary.Should().Be(failing.Sequence);
            failedRun.ScannedCount.Should().Be(0);
            var eventIds = new[] { failing.Id, healthy.Id };
            var authority = await db.AuthorityOutboxEvents.AsNoTracking().CountAsync(item => eventIds.Contains(item.Id));
            var projections = await db.MonitoringActivityProjections.AsNoTracking()
                .Where(item => eventIds.Contains(item.OutboxEventId)).Select(item => item.OutboxEventId).ToArrayAsync();
            var deliveries = await db.PlatformOutboxDeliveries.AsNoTracking()
                .Where(item => eventIds.Contains(item.OutboxEventId)).Select(item => item.OutboxEventId).ToArrayAsync();
            authority.Should().Be(2);
            projections.Should().Equal(healthy.Id);
            deliveries.Should().Equal(healthy.Id);
        }
        finally
        {
            await using var remove = source.CreateCommand($"DROP TRIGGER IF EXISTS {triggerName} ON monitoring.activity_projections; DROP FUNCTION IF EXISTS monitoring.{triggerName}();");
            await remove.ExecuteNonQueryAsync();
        }
    }

    [DockerRequiredFact]
    public async Task Scheduled_pass_should_project_later_scope_while_earlier_scope_lock_and_foreign_lease_are_held()
    {
        var fixtureId = Guid.NewGuid().ToString("N");
        var locked = Event($"scheduler-a-{fixtureId}");
        var leasedFirst = Event($"scheduler-b-{fixtureId}");
        var leasedSecond = Event(leasedFirst.ProjectId);
        var healthy = Event($"scheduler-c-{fixtureId}");
        var services = environment.GetFactory().Services;
        await using var setup = services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
        db.AuthorityOutboxEvents.AddRange(locked, leasedFirst, leasedSecond, healthy);
        await db.SaveChangesAsync();

        var checkpoint = await setup.ServiceProvider.GetRequiredService<IPlatformProjectionService>().RunAsync(
            new(null, leasedFirst.ProjectId, PlatformBackgroundMode.Incremental, "another-worker", BatchSize: 1),
            CancellationToken.None);
        checkpoint.Status.Should().Be(PlatformBackgroundRunStatus.Running);
        checkpoint.Scanned.Should().Be(1);
        var leaseBefore = await ReadLeaseAsync();

        await using (var heldScope = services.CreateAsyncScope())
        {
            var heldDb = heldScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            await using var held = await heldDb.Database.BeginTransactionAsync();
            var lockKey = $"platform-projection:system:{ProjectContext.IdentityKey(locked.ProjectId)}:{PlatformProjectionContract.ProjectionName}";
            await heldDb.AcquireTransactionLockAsync(lockKey);

            var healthyRun = await RunScheduledPassAsync(healthy.ProjectId, Guid.Empty);
            healthyRun.CoverageComplete.Should().BeTrue();
            healthyRun.ScannedCount.Should().Be(1);
            (await db.PlatformBackgroundRuns.AsNoTracking().AnyAsync(run => run.ProjectId == locked.ProjectId)).Should().BeFalse();
            (await ReadLeaseAsync()).Should().BeEquivalentTo(leaseBefore);
        }

        await db.PlatformBackgroundRuns.Where(run => run.Id == checkpoint.RunId)
            .ExecuteUpdateAsync(update => update.SetProperty(run => run.LeaseExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        var resumed = await RunScheduledPassAsync(leasedFirst.ProjectId, Guid.Empty);
        resumed.Id.Should().Be(checkpoint.RunId);
        resumed.Generation.Should().Be(checkpoint.Generation);
        resumed.AuthoritySequenceBoundary.Should().Be(checkpoint.AuthoritySequenceBoundary);
        resumed.ScannedCount.Should().Be(2);
        resumed.LeaseVersion.Should().Be(checkpoint.LeaseVersion + 1);
        (await db.PlatformBackgroundRuns.AsNoTracking().AnyAsync(run =>
            run.ProjectId == locked.ProjectId && run.Status == PlatformBackgroundRunStatus.Completed)).Should().BeTrue();

        var eventIds = new[] { locked.Id, leasedFirst.Id, leasedSecond.Id, healthy.Id };
        var deliveries = await db.PlatformOutboxDeliveries.AsNoTracking().Where(item => eventIds.Contains(item.OutboxEventId)).ToArrayAsync();
        deliveries.Select(item => item.OutboxEventId).Should().BeEquivalentTo(eventIds);
        deliveries.Should().OnlyContain(item => item.Attempt == 1);

        Task<PlatformBackgroundRun> ReadLeaseAsync() =>
            db.PlatformBackgroundRuns.AsNoTracking().SingleAsync(run => run.Id == checkpoint.RunId);
    }

    private async Task<PlatformBackgroundRun> RunScheduledPassAsync(string project, Guid previousRunId, PassFailureObserver? observer = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var worker = new PlatformProjectionHostedService(
            environment.GetFactory().Services.GetRequiredService<IServiceScopeFactory>(),
            observer is null ? NullLogger<PlatformProjectionHostedService>.Instance : observer);
        try
        {
            await worker.StartAsync(timeout.Token);
            while (true)
            {
                // A later poll could skip the failed scope during its retry delay.
                Assert.False(observer?.AbortedPass == true, "the projection failure aborted the poll");
                await using var scope = environment.GetFactory().Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
                var run = await db.PlatformBackgroundRuns.AsNoTracking().SingleOrDefaultAsync(
                    item => item.ProjectId == project && item.Id != previousRunId && item.Status == PlatformBackgroundRunStatus.Completed,
                    timeout.Token);
                if (run is not null) return run;
                await Task.Delay(50, timeout.Token);
            }
        }
        finally
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StopAsync(stopTimeout.Token);
        }
    }

    private static AuthorityOutboxEvent Event(string project, Guid? tenantId = null) => new()
    {
        TenantId = tenantId,
        ProjectId = project,
        Category = "Connections",
        AggregateType = "SourceConnection",
        AggregateId = Guid.NewGuid().ToString("D"),
        EventType = "Added",
        AuthorityRevision = 1,
        SecurityCritical = true,
        OccurredAt = DateTimeOffset.UtcNow
    };

    private sealed class DockerRequiredTheoryAttribute : TheoryAttribute
    {
        public DockerRequiredTheoryAttribute()
        {
            if (!DockerTestGate.Current.IsAvailable) Skip = DockerTestGate.Current.Reason;
        }
    }

    private sealed class PassFailureObserver(string failureMessage) : ILogger<PlatformProjectionHostedService>
    {
        private int abortedPass;

        public bool AbortedPass => Volatile.Read(ref abortedPass) != 0;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error &&
                exception?.GetBaseException() is PostgresException databaseError &&
                databaseError.MessageText == failureMessage &&
                formatter(state, exception) == "Platform monitoring projection pass failed; authority commits remain available for replay.")
            {
                Interlocked.Exchange(ref abortedPass, 1);
            }
        }
    }
}
