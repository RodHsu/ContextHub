using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Npgsql;

namespace Memory.IntegrationTests;

// This test owns the singleton in its class-specific PostgreSQL fixture. Keep these steps in
// one test so independent scenarios do not reset an active lease in the same database.
public sealed class ManagedCiphertextAuditStateStoreTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [DockerRequiredFact]
    public async Task Concurrent_workers_fence_expired_leases_and_preserve_a_completed_summary_across_restart()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var connectionString = environment.PostgresConnectionString
            ?? throw new InvalidOperationException("The isolated PostgreSQL fixture is unavailable.");
        await using var firstSource = NpgsqlDataSource.Create(connectionString);
        await using var secondSource = NpgsqlDataSource.Create(connectionString);
        var firstWorker = new ManagedCiphertextAuditStateStore(firstSource);
        var secondWorker = new ManagedCiphertextAuditStateStore(secondSource);
        var leaseDuration = TimeSpan.FromMinutes(5);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstClaim = ClaimAsync(firstWorker);
        var secondClaim = ClaimAsync(secondWorker);
        start.SetResult();
        var initial = (await Task.WhenAll(firstClaim, secondClaim)).OfType<ManagedCiphertextAuditLease>()
            .Should().ContainSingle().Which;
        initial.Progress.Should().BeNull();
        (await secondWorker.TryAcquireAsync(leaseDuration, ct)).Should().BeNull();

        var totals = new ManagedCiphertextAuditTotals(VerifiedChunks: 2, IntegrityFailures: 1, ObservedBytes: 128);
        var position = new ManagedCiphertextAuditPosition(
            Guid.Parse("30000000-0000-0000-0000-000000000000"),
            Guid.Parse("10000000-0000-0000-0000-000000000000"),
            Guid.Parse("20000000-0000-0000-0000-000000000000"),
            2, new string('a', 64));
        var progress = new ManagedCiphertextAuditProgress(position, totals, DateTimeOffset.UtcNow);

        // Move only the fixture's existing lease to the far side of the PostgreSQL clock.
        await using (var expire = firstSource.CreateCommand("""
            UPDATE authority.managed_ciphertext_audit_state
            SET lease_expires_at = clock_timestamp() - interval '1 second'
            WHERE scope = 1 AND lease_token = @token
            """))
        {
            expire.Parameters.AddWithValue("token", initial.Token);
            (await expire.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }

        (await firstWorker.SaveAsync(initial, progress, null, TimeSpan.Zero, ct)).Should().BeFalse();
        var takeover = (await secondWorker.TryAcquireAsync(leaseDuration, ct))!;
        takeover.Should().NotBeNull();
        takeover.Token.Should().NotBe(initial.Token).And.NotBe(Guid.Empty);
        takeover.Progress.Should().BeNull();
        (await firstWorker.SaveAsync(initial, progress, null, TimeSpan.Zero, ct)).Should().BeFalse();

        (await secondWorker.SaveAsync(takeover, progress, null, TimeSpan.FromMinutes(1), ct)).Should().BeTrue();
        (await firstWorker.TryAcquireAsync(leaseDuration, ct)).Should().BeNull();
        await using (var makeEligible = firstSource.CreateCommand("""
            UPDATE authority.managed_ciphertext_audit_state
            SET eligible_at = clock_timestamp() - interval '1 second'
            WHERE scope = 1 AND lease_token IS NULL
            """))
        {
            (await makeEligible.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }

        await using var restartedSource = NpgsqlDataSource.Create(connectionString);
        var restartedWorker = new ManagedCiphertextAuditStateStore(restartedSource);
        var resumed = (await restartedWorker.TryAcquireAsync(leaseDuration, ct))!;
        resumed.Should().NotBeNull();
        resumed.Progress.Should().Be(progress);

        var completion = new ManagedCiphertextAuditCompletion(totals, progress.StartedAt);
        (await restartedWorker.SaveAsync(resumed, null, completion, TimeSpan.Zero, ct)).Should().BeTrue();
        var finished = await ReadCompletionAsync();
        finished.Completion.Should().Be(completion);
        finished.HasProgress.Should().BeFalse();

        var nextRound = (await firstWorker.TryAcquireAsync(leaseDuration, ct))!;
        nextRound.Should().NotBeNull();
        nextRound.Progress.Should().BeNull();
        var nextProgress = new ManagedCiphertextAuditProgress(position, new ManagedCiphertextAuditTotals(), DateTimeOffset.UtcNow);
        (await firstWorker.SaveAsync(nextRound, nextProgress, null, TimeSpan.Zero, ct)).Should().BeTrue();
        var following = await ReadCompletionAsync();
        following.Completion.Should().Be(completion);
        following.CompletedAt.Should().Be(finished.CompletedAt);
        following.HasProgress.Should().BeTrue();

        async Task<ManagedCiphertextAuditLease?> ClaimAsync(ManagedCiphertextAuditStateStore worker)
        {
            await start.Task.WaitAsync(ct);
            return await worker.TryAcquireAsync(leaseDuration, ct);
        }

        async Task<(ManagedCiphertextAuditCompletion? Completion, DateTime CompletedAt, bool HasProgress)> ReadCompletionAsync()
        {
            await using var command = restartedSource.CreateCommand("""
                SELECT last_completion::text, last_completed_at, progress IS NOT NULL
                FROM authority.managed_ciphertext_audit_state
                WHERE scope = 1
                """);
            await using var reader = await command.ExecuteReaderAsync(ct);
            (await reader.ReadAsync(ct)).Should().BeTrue();
            return (JsonSerializer.Deserialize<ManagedCiphertextAuditCompletion>(reader.GetString(0), JsonOptions),
                reader.GetDateTime(1), reader.GetBoolean(2));
        }
    }
}
