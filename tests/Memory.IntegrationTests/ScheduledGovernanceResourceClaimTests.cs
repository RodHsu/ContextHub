using System.Data;
using FluentAssertions;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace Memory.IntegrationTests;

public sealed class ScheduledGovernanceResourceClaimTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [Fact]
    public void Admission_should_stop_only_below_five_seconds_before_the_original_trigger()
    {
        var trigger = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        ScheduledGovernanceResourceClaimStore.CanAccept(trigger.AddSeconds(-5), trigger).Should().BeTrue();
        ScheduledGovernanceResourceClaimStore.CanAccept(trigger.AddSeconds(-5).AddTicks(10), trigger).Should().BeFalse();
        ScheduledGovernanceResourceClaimStore.CanAccept(trigger.AddMinutes(1), trigger).Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Canonical_shared_resource_should_have_one_claim_winner_while_different_resources_can_proceed()
    {
        var source = environment.GetFactory().Services.GetRequiredService<NpgsqlDataSource>();
        var fixtureConnection = environment.PostgresConnectionString
            ?? throw new InvalidOperationException("The isolated PostgreSQL fixture is unavailable.");
        await using var separateSource = NpgsqlDataSource.Create(fixtureConnection);
        var firstStore = new ScheduledGovernanceResourceClaimStore(source);
        var secondStore = new ScheduledGovernanceResourceClaimStore(separateSource);
        var tenant = Guid.NewGuid();
        var firstOwner = Owner(tenant);
        var secondOwner = Owner(tenant);
        var target = Target("Shared");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var now = await ReadTimeAsync(source, deadline.Token);

        async Task<ScheduledGovernanceResourceLease?> StartAsync(
            ScheduledGovernanceResourceClaimStore store, ScheduledGovernanceClaimOwner owner, ScheduledGovernanceClaimTarget resource)
        {
            await start.Task.WaitAsync(deadline.Token);
            return await store.TryAcquireAsync(owner, [resource], now.AddMinutes(10), now.AddMinutes(2),
                ScheduledGovernanceResourceClaimStore.DefaultLeaseDuration, deadline.Token);
        }

        var first = StartAsync(firstStore, firstOwner, target);
        var second = StartAsync(secondStore, secondOwner, target with { ProjectId = "sHARED" });
        start.SetResult();
        var result = await Task.WhenAll(first, second);
        result.Count(lease => lease is not null).Should().Be(1);
        var winner = result.Single(lease => lease is not null)!;
        var other = winner.Owner == firstOwner ? secondOwner : firstOwner;
        winner.Fences.Should().ContainSingle().Which.Epoch.Should().Be(1);

        await using var connection = await source.OpenConnectionAsync(deadline.Token);
        await using var write = await connection.BeginTransactionAsync(IsolationLevel.Serializable, deadline.Token);
        (await firstStore.TryLockForWriteAsync(write, winner, deadline.Token)).Should().BeTrue();
        (await secondStore.TryAcquireAsync(other, [target], now.AddMinutes(10), now.AddMinutes(2),
            ScheduledGovernanceResourceClaimStore.DefaultLeaseDuration, deadline.Token)).Should().BeNull();
        (await secondStore.TryAcquireAsync(other, [Target("Shared")], now.AddMinutes(10), now.AddMinutes(2),
            ScheduledGovernanceResourceClaimStore.DefaultLeaseDuration, deadline.Token)).Should().NotBeNull();
    }

    [DockerRequiredFact]
    public async Task Stale_owner_should_not_renew_release_or_write_after_expiry_and_takeover()
    {
        var source = environment.GetFactory().Services.GetRequiredService<NpgsqlDataSource>();
        var store = new ScheduledGovernanceResourceClaimStore(source);
        var tenant = Guid.NewGuid();
        var firstOwner = Owner(tenant);
        var target = Target("fixture-claim");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var now = await ReadTimeAsync(source, timeout.Token);
        var deadline = now.AddMinutes(2);
        var duration = ScheduledGovernanceResourceClaimStore.DefaultLeaseDuration;
        var old = await store.TryAcquireAsync(firstOwner, [target], now.AddMinutes(10), deadline, duration, timeout.Token);
        old.Should().NotBeNull();
        (await store.TryRenewAsync(old!, timeout.Token)).Should().BeTrue();
        (await ReadExpiryAsync(source, tenant, target.ResourceId, timeout.Token)).Should().Be(deadline);
        await ExpireAsync(source, tenant, target.ResourceId, timeout.Token);
        (await store.TryRenewAsync(old!, timeout.Token)).Should().BeFalse();
        (await store.TryReleaseAsync(old!, timeout.Token)).Should().BeFalse();

        var current = await store.TryAcquireAsync(Owner(tenant), [target], now.AddMinutes(10), deadline, duration, timeout.Token);
        current.Should().NotBeNull();
        current!.Fences.Single().Epoch.Should().Be(old!.Fences.Single().Epoch + 1);
        (await store.TryRenewAsync(old, timeout.Token)).Should().BeFalse();
        (await store.TryReleaseAsync(old, timeout.Token)).Should().BeFalse();

        await using (var connection = await source.OpenConnectionAsync(timeout.Token))
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, timeout.Token))
        {
            (await store.TryLockForWriteAsync(transaction, old, timeout.Token)).Should().BeFalse();
            (await store.TryLockForWriteAsync(transaction, current, timeout.Token)).Should().BeTrue();
        }

        (await store.TryReleaseAsync(current, timeout.Token)).Should().BeTrue();
        var afterRelease = await store.TryAcquireAsync(firstOwner, [target], now.AddMinutes(10), deadline, duration, timeout.Token);
        afterRelease.Should().NotBeNull();
        afterRelease!.Fences.Single().Epoch.Should().Be(current.Fences.Single().Epoch + 1);
    }

    [DockerRequiredFact]
    public async Task Contention_should_leave_no_partial_claim_and_cutoff_should_allow_already_admitted_work()
    {
        var source = environment.GetFactory().Services.GetRequiredService<NpgsqlDataSource>();
        var store = new ScheduledGovernanceResourceClaimStore(source);
        var tenant = Guid.NewGuid();
        var firstOwner = Owner(tenant);
        var secondOwner = Owner(tenant);
        var available = Target("a-governance-claim");
        var busy = Target("b-governance-claim");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var now = await ReadTimeAsync(source, timeout.Token);
        var trigger = now.AddSeconds(4);
        var deadline = now.AddMinutes(2);
        var duration = ScheduledGovernanceResourceClaimStore.DefaultLeaseDuration;
        var existing = await store.TryAcquireAsync(firstOwner, [busy], now.AddMinutes(10), deadline, duration, timeout.Token);
        existing.Should().NotBeNull();
        (await store.TryAcquireAsync(secondOwner, [busy, available], now.AddMinutes(10), deadline, duration, timeout.Token)).Should().BeNull();
        (await ReadExpiryAsync(source, tenant, available.ResourceId, timeout.Token)).Should().BeNull();
        (await store.TryAcquireAsync(secondOwner, [available], trigger, deadline, duration, timeout.Token)).Should().BeNull();
        (await store.TryRenewAsync(existing!, timeout.Token)).Should().BeTrue();
        (await store.TryReleaseAsync(existing!, timeout.Token)).Should().BeTrue();
        var merged = await store.TryAcquireAsync(secondOwner, [busy, available], now.AddMinutes(10), deadline, duration, timeout.Token);
        merged.Should().NotBeNull();
        merged!.Fences.Select(item => item.ResourceId).Should().Equal(available.ResourceId, busy.ResourceId);
    }

    [DockerRequiredFact]
    public async Task Adding_authority_to_a_claim_should_be_atomic_and_fence_the_smaller_lease()
    {
        var source = environment.GetFactory().Services.GetRequiredService<NpgsqlDataSource>();
        var store = new ScheduledGovernanceResourceClaimStore(source);
        var owner = Owner(Guid.NewGuid());
        var other = Owner(owner.TenantId);
        var insight = Target("claim-scope") with { Kind = ScheduledGovernanceResourceKind.ConversationInsight };
        var available = Target(insight.ProjectId) with { ResourceId = Guid.Parse("00000000-0000-0000-0000-000000000001") };
        var busy = Target(insight.ProjectId) with { ResourceId = Guid.Parse("00000000-0000-0000-0000-000000000002") };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var now = await ReadTimeAsync(source, ct);
        var trigger = now.AddMinutes(10);
        var deadline = now.AddMinutes(2);
        var duration = ScheduledGovernanceResourceClaimStore.DefaultLeaseDuration;
        var initial = await store.TryAcquireAsync(owner, [insight], trigger, deadline, duration, ct);
        var occupied = await store.TryAcquireAsync(other, [busy], trigger, deadline, duration, ct);
        initial.Should().NotBeNull();
        occupied.Should().NotBeNull();
        (await store.TryExtendAsync(initial!, [available, busy], trigger, ct)).Should().BeNull();
        (await ReadExpiryAsync(source, owner.TenantId, available.ResourceId, ct)).Should().BeNull();
        (await store.TryRenewAsync(initial!, ct)).Should().BeTrue();
        (await store.TryReleaseAsync(occupied!, ct)).Should().BeTrue();

        (await store.TryExtendAsync(initial!, [available, busy], now.AddSeconds(4), ct)).Should().BeNull();
        var expanded = await store.TryExtendAsync(initial!, [available, busy], trigger, ct);
        expanded.Should().NotBeNull();
        expanded!.Fences.Select(item => item.ResourceId).Should().Equal(available.ResourceId, busy.ResourceId, insight.ResourceId);
        expanded.Fences.Single(item => item.ResourceId == insight.ResourceId).Epoch.Should().Be(initial!.Fences.Single().Epoch + 1);
        expanded.CompletionDeadline.Should().Be(deadline);
        (await store.TryReleaseAsync(initial, ct)).Should().BeFalse();
        (await store.TryRenewAsync(initial, ct)).Should().BeFalse();
        (await store.TryReleaseAsync(expanded, ct)).Should().BeTrue();
    }

    [DockerRequiredFact]
    public async Task Preparation_renews_while_active_and_joins_before_rotation()
    {
        var source = environment.GetFactory().Services.GetRequiredService<NpgsqlDataSource>();
        var store = new ScheduledGovernanceResourceClaimStore(source);
        var renewal = new ScheduledGovernanceClaimRenewal(store, TimeProvider.System);
        var owner = Owner(Guid.NewGuid());
        var resource = Target("renewal");
        var authority = Target(resource.ProjectId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var now = await ReadTimeAsync(source, ct);
        var trigger = now.AddMinutes(5);
        var deadline = now.AddMinutes(2);
        var lease = await store.TryAcquireAsync(owner, [resource], trigger, deadline, TimeSpan.FromSeconds(30), ct);
        lease.Should().NotBeNull();

        var result = await renewal.PrepareAsync(lease!, async token =>
        {
            var firstExpiry = await ReadExpiryAsync(source, owner.TenantId, resource.ResourceId, token);
            firstExpiry.Should().NotBeNull();
            while (await ReadExpiryAsync(source, owner.TenantId, resource.ResourceId, token) <= firstExpiry)
                await Task.Delay(TimeSpan.FromMilliseconds(20), token);
            return "prepared";
        }, ct, TimeSpan.FromMilliseconds(150));

        result.Should().Be("prepared");
        var extended = await store.TryExtendAsync(lease!, [authority], trigger, ct);
        extended.Should().NotBeNull();
        (await store.TryReleaseAsync(lease!, ct)).Should().BeFalse();
        (await store.TryReleaseAsync(extended!, ct)).Should().BeTrue();
    }

    [DockerRequiredFact]
    public async Task Preparation_is_cancelled_when_renewal_loses_its_database_lease()
    {
        var source = environment.GetFactory().Services.GetRequiredService<NpgsqlDataSource>();
        var store = new ScheduledGovernanceResourceClaimStore(source);
        var renewal = new ScheduledGovernanceClaimRenewal(store, TimeProvider.System);
        var owner = Owner(Guid.NewGuid());
        var resource = Target("lost-renewal");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var now = await ReadTimeAsync(source, ct);
        var trigger = now.AddMinutes(5);
        var deadline = now.AddMinutes(2);
        var lease = await store.TryAcquireAsync(owner, [resource], trigger, deadline, TimeSpan.FromSeconds(30), ct);
        lease.Should().NotBeNull();

        var result = await renewal.PrepareAsync(lease!, async token =>
        {
            await ExpireAsync(source, owner.TenantId, resource.ResourceId, token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "should not be handed off";
        }, ct, TimeSpan.FromMilliseconds(150));

        result.Should().BeNull();
        ct.IsCancellationRequested.Should().BeFalse();
        var next = await store.TryAcquireAsync(Owner(owner.TenantId), [resource], trigger, deadline,
            TimeSpan.FromSeconds(30), ct);
        next.Should().NotBeNull();
        (await store.TryReleaseAsync(next!, ct)).Should().BeTrue();
    }

    [DockerRequiredFact]
    public async Task Guarded_insight_effect_should_commit_receipt_and_release_related_claims_only_with_the_write()
    {
        var services = environment.GetFactory().Services;
        var source = services.GetRequiredService<NpgsqlDataSource>();
        var store = new ScheduledGovernanceResourceClaimStore(source);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var now = await ReadTimeAsync(source, ct);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var creator = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin", ct);
        var owner = Owner(creator.TenantId) with { UserId = creator.Id };
        var project = $"claim-effect-{Guid.NewGuid():N}";
        var session = new ConversationSession
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.UserId,
            ConversationId = project,
            ProjectId = project,
            ProjectName = project,
            SourceSystem = "claim-test",
            LastTurnId = "turn-1",
            StartedAt = now,
            LastCheckpointAt = now,
            UpdatedAt = now
        };
        var checkpoint = new ConversationCheckpoint
        {
            Session = session,
            TenantId = owner.TenantId,
            OwnerUserId = owner.UserId,
            ConversationId = project,
            TurnId = "turn-1",
            ProjectId = project,
            SourceSystem = session.SourceSystem,
            DedupKey = project,
            CreatedAt = now
        };
        var insight = new ConversationInsight
        {
            Session = session,
            Checkpoint = checkpoint,
            TenantId = owner.TenantId,
            OwnerUserId = owner.UserId,
            ConversationId = project,
            TurnId = "turn-1",
            ProjectId = project,
            SourceSystem = session.SourceSystem,
            DedupKey = project,
            PromotionStatus = ConversationPromotionStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ConversationInsights.Add(insight);
        await db.SaveChangesAsync(ct);

        var target = new ScheduledGovernanceClaimTarget(project, ScheduledGovernanceResourceKind.ConversationInsight, insight.Id);
        var related = Target(project);
        var batch = new[] { target, related };
        var effect = new ScheduledGovernanceInsightEffect(project, insight.Id, related.ResourceId, now, new string('a', 64));
        var releaseBy = now.AddMinutes(2);
        var duration = ScheduledGovernanceResourceClaimStore.DefaultLeaseDuration;
        var lease = await store.TryAcquireAsync(owner, batch, now.AddMinutes(10), releaseBy, duration, ct);
        lease.Should().NotBeNull();
        var writes = 0;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using (var changed = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            var stale = effect with { ReviewedUpdatedAt = now.AddTicks(-10) };
            (await store.TryCompleteInsightAsync(changed, lease!, stale, token => WriteAsync(changed, token), ct)).Should().BeNull();
            writes.Should().Be(0);
            await changed.CommitAsync(ct);
        }

        await using (var rolledBack = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            (await store.TryCompleteInsightAsync(rolledBack, lease!, effect, token => WriteAsync(rolledBack, token), ct)).Should().NotBeNull();
            await rolledBack.RollbackAsync(ct);
        }
        (await ReadStatusAsync()).Should().Be(ConversationPromotionStatus.Pending);
        (await store.TryAcquireAsync(Owner(owner.TenantId), [related], now.AddMinutes(10), releaseBy, duration, ct)).Should().BeNull();

        await using (var expiresBeforeReceipt = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            var complete = () => store.TryCompleteInsightAsync(expiresBeforeReceipt, lease!, effect, async token =>
            {
                var outcome = await WriteAsync(expiresBeforeReceipt, token);
                await using var expireClaim = new NpgsqlCommand("""
                    UPDATE authority.scheduled_governance_resource_claims SET expires_at = clock_timestamp() - interval '1 second'
                    WHERE tenant_id = @tenant AND resource_id = @insight
                    """, connection, expiresBeforeReceipt);
                expireClaim.Parameters.AddWithValue("tenant", NpgsqlDbType.Uuid, owner.TenantId);
                expireClaim.Parameters.AddWithValue("insight", NpgsqlDbType.Uuid, insight.Id);
                (await expireClaim.ExecuteNonQueryAsync(token)).Should().Be(1);
                return outcome;
            }, ct);
            await complete.Should().ThrowAsync<InvalidOperationException>().WithMessage("*current claim and receipt*");
            await expiresBeforeReceipt.RollbackAsync(ct);
        }
        (await ReadStatusAsync()).Should().Be(ConversationPromotionStatus.Pending);

        ScheduledGovernanceClaimReceipt? receipt;
        await using (var committed = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            receipt = await store.TryCompleteInsightAsync(committed, lease!, effect, token => WriteAsync(committed, token), ct);
            receipt.Should().NotBeNull();
            await committed.CommitAsync(ct);
        }
        (await ReadStatusAsync()).Should().Be(ConversationPromotionStatus.Skipped);
        writes.Should().Be(3);

        var restarted = await store.TryAcquireAsync(owner with { WorkerId = Guid.NewGuid() },
            batch, now.AddMinutes(10), releaseBy, duration, ct);
        restarted.Should().NotBeNull();
        await using (var replay = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            var readBack = await store.TryCompleteInsightAsync(replay, restarted!, effect, token => WriteAsync(replay, token), ct);
            readBack.Should().Be(receipt);
            var differentRequest = effect with { RequestHash = new string('b', 64) };
            (await store.TryCompleteInsightAsync(replay, restarted!, differentRequest, token => WriteAsync(replay, token), ct)).Should().BeNull();
            writes.Should().Be(3);
            await replay.CommitAsync(ct);
        }
        (await store.TryReleaseAsync(restarted!, ct)).Should().BeTrue();

        Task<ConversationPromotionStatus> ReadStatusAsync() =>
            db.ConversationInsights.AsNoTracking().Where(item => item.Id == insight.Id).Select(item => item.PromotionStatus).SingleAsync(ct);

        async Task<ScheduledGovernanceClaimOutcome> WriteAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
        {
            writes++;
            await using var command = new NpgsqlCommand("""
                UPDATE conversation_insights SET promotion_status = 'Skipped', updated_at = clock_timestamp()
                WHERE id = @insight AND tenant_id = @tenant AND owner_user_id = @owner AND updated_at = @observed
                """, connection, transaction);
            command.Parameters.AddWithValue("insight", NpgsqlDbType.Uuid, insight.Id);
            command.Parameters.AddWithValue("tenant", NpgsqlDbType.Uuid, owner.TenantId);
            command.Parameters.AddWithValue("owner", NpgsqlDbType.Uuid, owner.UserId);
            command.Parameters.AddWithValue("observed", NpgsqlDbType.TimestampTz, now);
            (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
            return ScheduledGovernanceClaimOutcome.Applied;
        }
    }

    private static ScheduledGovernanceClaimOwner Owner(Guid tenant) =>
        new(tenant, Guid.NewGuid(), Guid.NewGuid(), $"fixture-{Guid.NewGuid():N}");

    private static ScheduledGovernanceClaimTarget Target(string project) =>
        new(project, ScheduledGovernanceResourceKind.MemoryItem, Guid.NewGuid());

    private static async Task<DateTimeOffset> ReadTimeAsync(NpgsqlDataSource source, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand("SELECT clock_timestamp()");
        return new((DateTime)(await command.ExecuteScalarAsync(cancellationToken))!);
    }

    private static async Task<DateTimeOffset?> ReadExpiryAsync(
        NpgsqlDataSource source, Guid tenant, Guid resource, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand("""
            SELECT expires_at FROM authority.scheduled_governance_resource_claims
            WHERE tenant_id = @tenant AND resource_id = @resource
            """);
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Uuid, tenant);
        command.Parameters.AddWithValue("resource", NpgsqlDbType.Uuid, resource);
        return await command.ExecuteScalarAsync(cancellationToken) is DateTime expiry ? new(expiry) : null;
    }

    private static async Task ExpireAsync(
        NpgsqlDataSource source, Guid tenant, Guid resource, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand("""
            UPDATE authority.scheduled_governance_resource_claims SET expires_at = clock_timestamp() - interval '1 second'
            WHERE tenant_id = @tenant AND resource_id = @resource
            """);
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Uuid, tenant);
        command.Parameters.AddWithValue("resource", NpgsqlDbType.Uuid, resource);
        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
    }
}
