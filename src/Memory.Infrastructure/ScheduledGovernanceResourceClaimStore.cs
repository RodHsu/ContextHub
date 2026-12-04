using System.Data;
using System.Security.Cryptography;
using Memory.Application;
using Npgsql;
using NpgsqlTypes;

namespace Memory.Infrastructure;

internal enum ScheduledGovernanceResourceKind : short
{
    MemoryItem = 1,
    ConversationInsight = 2
}

internal readonly record struct ScheduledGovernanceClaimTarget(
    string ProjectId, ScheduledGovernanceResourceKind Kind, Guid ResourceId);

internal readonly record struct ScheduledGovernanceClaimOwner(Guid TenantId, Guid UserId, Guid WorkerId, string RunId);

internal readonly record struct ScheduledGovernanceClaimFence(
    string ProjectKey, ScheduledGovernanceResourceKind Kind, Guid ResourceId, long Epoch);

internal sealed class ScheduledGovernanceResourceLease(
    ScheduledGovernanceClaimOwner owner, byte[] token, IReadOnlyList<ScheduledGovernanceClaimFence> fences,
    TimeSpan duration, DateTimeOffset completionDeadline)
{
    internal ScheduledGovernanceClaimOwner Owner { get; } = owner;
    private readonly byte[] leaseToken = token;
    internal IReadOnlyList<ScheduledGovernanceClaimFence> Fences { get; } = fences;
    internal TimeSpan Duration { get; } = duration;
    internal DateTimeOffset CompletionDeadline { get; } = completionDeadline;
    internal byte[] HashToken() => SHA256.HashData(leaseToken);
}

// Callers supply targets from the authoritative rows after checking ACLs. The claim store
// fences processing and does not provide authorization to read a resource or apply an action.
internal sealed class ScheduledGovernanceResourceClaimStore(NpgsqlDataSource dataSource)
{
    internal static TimeSpan DefaultLeaseDuration { get; } = TimeSpan.FromSeconds(180);
    internal static TimeSpan DefaultRenewalInterval { get; } = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AdmissionCutoff = TimeSpan.FromSeconds(5);

    internal static bool CanAccept(DateTimeOffset databaseTime, DateTimeOffset nextPlannedTrigger) =>
        nextPlannedTrigger - databaseTime >= AdmissionCutoff;

    internal async Task<ScheduledGovernanceResourceLease?> TryAcquireAsync(
        ScheduledGovernanceClaimOwner owner, IReadOnlyCollection<ScheduledGovernanceClaimTarget> targets,
        DateTimeOffset nextPlannedTrigger, DateTimeOffset completionDeadline, TimeSpan duration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (owner.TenantId == Guid.Empty || owner.UserId == Guid.Empty || owner.WorkerId == Guid.Empty ||
            string.IsNullOrWhiteSpace(owner.RunId))
            throw new ArgumentException("A tenant, user, worker, and run identify the lease owner.", nameof(owner));
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration));
        if (targets.Count == 0 || targets.Any(t => string.IsNullOrWhiteSpace(t.ProjectId) ||
            t.ResourceId == Guid.Empty || !Enum.IsDefined(t.Kind)))
            throw new ArgumentException("Claims require one or more concrete authority resources.", nameof(targets));

        var resources = targets
            .Select(t => new ScheduledGovernanceClaimFence(ProjectContext.IdentityKey(t.ProjectId), t.Kind, t.ResourceId, 0))
            .Distinct()
            .OrderBy(t => t.ProjectKey, StringComparer.Ordinal)
            .ThenBy(t => t.Kind)
            .ThenBy(t => t.ResourceId)
            .ToArray();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!await TryLockAsync(transaction, owner.TenantId, resources, cancellationToken))
            return null;

        var observed = await ReadTimeAsync(transaction, cancellationToken);
        if (!CanAccept(observed, nextPlannedTrigger) || completionDeadline <= observed)
            return null;

        var deadline = completionDeadline.ToUniversalTime();
        var durationUntilDeadline = deadline - observed;
        var expires = observed + (duration < durationUntilDeadline ? duration : durationUntilDeadline);
        var token = RandomNumberGenerator.GetBytes(32);
        var hash = SHA256.HashData(token);
        var claims = new List<ScheduledGovernanceClaimFence>(resources.Length);
        foreach (var resource in resources)
        {
            await using var command = CreateTargetCommand(transaction, owner.TenantId, resource, """
                INSERT INTO authority.scheduled_governance_resource_claims AS claim
                    (tenant_id, project_key, resource_kind, resource_id, fence, owner_user_id, worker_id, run_id,
                     token_hash, expires_at, completion_deadline)
                VALUES (@tenant, @project, @kind, @resource, 1, @owner, @worker, @run, @token_hash, @expires, @deadline)
                ON CONFLICT (tenant_id, project_key, resource_kind, resource_id) DO UPDATE
                SET fence = claim.fence + 1, owner_user_id = EXCLUDED.owner_user_id, worker_id = EXCLUDED.worker_id,
                    run_id = EXCLUDED.run_id, token_hash = EXCLUDED.token_hash, expires_at = EXCLUDED.expires_at,
                    completion_deadline = EXCLUDED.completion_deadline
                WHERE claim.token_hash IS NULL OR claim.expires_at <= @observed
                RETURNING fence
                """);
            AddOwner(command, owner, hash);
            command.Parameters.AddWithValue("observed", NpgsqlDbType.TimestampTz, observed);
            command.Parameters.AddWithValue("expires", NpgsqlDbType.TimestampTz, expires);
            command.Parameters.AddWithValue("deadline", NpgsqlDbType.TimestampTz, deadline);
            if (await command.ExecuteScalarAsync(cancellationToken) is not long epoch)
                return null;

            claims.Add(resource with { Epoch = epoch });
        }

        await transaction.CommitAsync(cancellationToken);
        return new(owner, token, claims.AsReadOnly(), duration, deadline);
    }

    internal Task<bool> TryRenewAsync(ScheduledGovernanceResourceLease lease, CancellationToken cancellationToken) =>
        ChangeLeaseAsync(lease, release: false, cancellationToken);

    internal Task<bool> TryReleaseAsync(ScheduledGovernanceResourceLease lease, CancellationToken cancellationToken) =>
        ChangeLeaseAsync(lease, release: true, cancellationToken);

    // Use the transaction that will perform the guarded write. The claim rows remain locked
    // until that transaction finishes, and a stale serializable snapshot cannot pass FOR UPDATE.
    internal async Task<bool> TryLockForWriteAsync(
        NpgsqlTransaction transaction, ScheduledGovernanceResourceLease lease, CancellationToken cancellationToken)
    {
        if (!await TryLockAsync(transaction, lease.Owner.TenantId, lease.Fences, cancellationToken))
            return false;

        var hash = lease.HashToken();
        foreach (var resource in lease.Fences)
        {
            await using var command = CreateCurrentClaimCommand(transaction, lease.Owner, hash, resource,
                "SELECT fence FROM authority.scheduled_governance_resource_claims WHERE " + CurrentClaimPredicate + " FOR UPDATE");
            if (await command.ExecuteScalarAsync(cancellationToken) is not long)
                return false;
        }

        return true;
    }

    private async Task<bool> ChangeLeaseAsync(ScheduledGovernanceResourceLease lease, bool release, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!await TryLockAsync(transaction, lease.Owner.TenantId, lease.Fences, cancellationToken))
            return false;

        var observed = await ReadTimeAsync(transaction, cancellationToken);
        if (lease.CompletionDeadline <= observed)
            return false;

        var remaining = lease.CompletionDeadline - observed;
        var expiration = observed + (lease.Duration < remaining ? lease.Duration : remaining);
        var hash = lease.HashToken();
        var update = release
            ? """
                UPDATE authority.scheduled_governance_resource_claims
                SET owner_user_id = NULL, worker_id = NULL, run_id = NULL, token_hash = NULL,
                    expires_at = NULL, completion_deadline = NULL
                WHERE
                """
            : "UPDATE authority.scheduled_governance_resource_claims SET expires_at = @expires WHERE";
        foreach (var resource in lease.Fences)
        {
            await using var command = CreateCurrentClaimCommand(transaction, lease.Owner, hash, resource, update + " " + CurrentClaimPredicate);
            if (!release)
                command.Parameters.AddWithValue("expires", NpgsqlDbType.TimestampTz, expiration);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                return false;
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private const string CurrentClaimPredicate = """
        tenant_id = @tenant AND project_key = @project AND resource_kind = @kind AND resource_id = @resource
        AND fence = @epoch AND owner_user_id = @owner AND worker_id = @worker AND run_id = @run
        AND token_hash = @token_hash AND expires_at > clock_timestamp()
        """;

    private static async Task<bool> TryLockAsync(
        NpgsqlTransaction transaction, Guid tenant, IEnumerable<ScheduledGovernanceClaimFence> targets, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_xact_lock(hashtextextended(@key, 0))", transaction.Connection, transaction);
        var key = command.Parameters.Add("key", NpgsqlDbType.Text);
        foreach (var target in targets)
        {
            key.Value = FormattableString.Invariant(
                $"scheduled-governance-resource:{tenant:D}:{target.ProjectKey.Length}:{target.ProjectKey}:{(short)target.Kind}:{target.ResourceId:D}");
            if (await command.ExecuteScalarAsync(cancellationToken) is not true)
                return false;
        }

        return true;
    }

    private static async Task<DateTimeOffset> ReadTimeAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT clock_timestamp()", transaction.Connection, transaction);
        return await command.ExecuteScalarAsync(cancellationToken) is DateTime timestamp
            ? new DateTimeOffset(timestamp)
            : throw new InvalidOperationException("PostgreSQL did not return its current timestamp.");
    }

    private static NpgsqlCommand CreateTargetCommand(
        NpgsqlTransaction transaction, Guid tenant, ScheduledGovernanceClaimFence resource, string sql)
    {
        var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Uuid, tenant);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Text, resource.ProjectKey);
        command.Parameters.AddWithValue("kind", NpgsqlDbType.Smallint, (short)resource.Kind);
        command.Parameters.AddWithValue("resource", NpgsqlDbType.Uuid, resource.ResourceId);
        return command;
    }

    private static NpgsqlCommand CreateCurrentClaimCommand(NpgsqlTransaction transaction, ScheduledGovernanceClaimOwner owner,
        byte[] hash, ScheduledGovernanceClaimFence resource, string sql)
    {
        var command = CreateTargetCommand(transaction, owner.TenantId, resource, sql);
        AddOwner(command, owner, hash);
        command.Parameters.AddWithValue("epoch", NpgsqlDbType.Bigint, resource.Epoch);
        return command;
    }

    private static void AddOwner(NpgsqlCommand command, ScheduledGovernanceClaimOwner owner, byte[] hash)
    {
        command.Parameters.AddWithValue("owner", NpgsqlDbType.Uuid, owner.UserId);
        command.Parameters.AddWithValue("worker", NpgsqlDbType.Uuid, owner.WorkerId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Text, owner.RunId);
        command.Parameters.AddWithValue("token_hash", NpgsqlDbType.Bytea, hash);
    }
}
