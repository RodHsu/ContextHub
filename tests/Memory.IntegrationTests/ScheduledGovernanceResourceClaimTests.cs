using System.Data;
using FluentAssertions;
using Memory.Infrastructure;
using Memory.Tests.Shared;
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
