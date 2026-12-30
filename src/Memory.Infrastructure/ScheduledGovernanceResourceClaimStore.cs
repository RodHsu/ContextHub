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

internal enum ScheduledGovernanceClaimOutcome : short
{
    Applied = 1,
    NoChange = 2
}

internal sealed record ScheduledGovernanceInsightEffect(
    string ProjectId, Guid InsightId, Guid EvidenceMemoryId, DateTimeOffset ReviewedUpdatedAt, string RequestHash);

internal sealed record ScheduledGovernanceClaimReceipt(
    Guid Id, ScheduledGovernanceClaimOutcome Outcome, DateTimeOffset CompletedAt);

internal sealed record ScheduledGovernancePendingInsight(Guid InsightId, DateTimeOffset ReviewedUpdatedAt);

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
        DateTimeOffset nextPlannedTrigger, DateTimeOffset completionDeadline, TimeSpan duration, CancellationToken cancellationToken,
        DateTimeOffset? plannedTrigger = null)
    {
        if (owner.TenantId == Guid.Empty || owner.UserId == Guid.Empty || owner.WorkerId == Guid.Empty ||
            string.IsNullOrWhiteSpace(owner.RunId))
            throw new ArgumentException("A tenant, user, worker, and run identify the lease owner.", nameof(owner));
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration));
        var resources = SortFences(NormalizeTargets(targets)).ToArray();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!await TryLockAsync(transaction, owner.TenantId, resources, cancellationToken))
            return null;

        var observed = await ReadTimeAsync(transaction, cancellationToken);
        if (observed < plannedTrigger || !CanAccept(observed, nextPlannedTrigger) || completionDeadline <= observed)
            return null;

        var deadline = completionDeadline.ToUniversalTime();
        var durationUntilDeadline = deadline - observed;
        var expires = observed + (duration < durationUntilDeadline ? duration : durationUntilDeadline);
        var token = RandomNumberGenerator.GetBytes(32);
        var hash = SHA256.HashData(token);
        var claims = new List<ScheduledGovernanceClaimFence>(resources.Length);
        foreach (var resource in resources)
        {
            var claim = await TryClaimLockedAsync(transaction, owner, resource, hash, observed, expires, deadline, cancellationToken);
            if (claim is null)
                return null;

            claims.Add(claim.Value);
        }

        await transaction.CommitAsync(cancellationToken);
        return new(owner, token, claims.AsReadOnly(), duration, deadline);
    }

    // Reserve an Insight before reading it, then attach its exact authority before
    // passing the grouped lease to the evidence-guarded writer.
    internal async Task<ScheduledGovernanceResourceLease?> TryExtendAsync(
        ScheduledGovernanceResourceLease lease, IReadOnlyCollection<ScheduledGovernanceClaimTarget> targets,
        DateTimeOffset nextPlannedTrigger, CancellationToken cancellationToken)
    {
        var additional = NormalizeTargets(targets).Except(lease.Fences.Select(t => t with { Epoch = 0 })).ToArray();
        var sorted = SortFences(lease.Fences.Concat(additional)).ToArray();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!await TryLockAsync(transaction, lease.Owner.TenantId, sorted, cancellationToken))
            return null;

        var observed = await ReadTimeAsync(transaction, cancellationToken);
        if (observed >= lease.CompletionDeadline || (additional.Length > 0 && !CanAccept(observed, nextPlannedTrigger)))
            return null;

        var hash = lease.HashToken();
        var expires = lease.CompletionDeadline;
        foreach (var resource in lease.Fences)
        {
            await using var command = CreateCurrentClaimCommand(transaction, lease.Owner, hash, resource,
                "SELECT expires_at FROM authority.scheduled_governance_resource_claims WHERE " + CurrentClaimPredicate);
            if (await command.ExecuteScalarAsync(cancellationToken) is not DateTime expiration)
                return null;
            if (expiration < expires.UtcDateTime)
                expires = new DateTimeOffset(expiration);
        }

        if (additional.Length == 0)
            return lease;

        // Rotating each existing fence prevents an earlier, smaller lease from
        // independently renewing or releasing part of the newly grouped lease.
        var nextToken = RandomNumberGenerator.GetBytes(32);
        var nextHash = SHA256.HashData(nextToken);
        var claims = new List<ScheduledGovernanceClaimFence>(sorted.Length);
        foreach (var resource in sorted)
        {
            if (resource.Epoch > 0)
            {
                await using var rotate = CreateCurrentClaimCommand(transaction, lease.Owner, hash, resource,
                    "UPDATE authority.scheduled_governance_resource_claims SET token_hash = @new_hash, fence = fence + 1 WHERE "
                    + CurrentClaimPredicate + " RETURNING fence");
                rotate.Parameters.AddWithValue("new_hash", NpgsqlDbType.Bytea, nextHash);
                if (await rotate.ExecuteScalarAsync(cancellationToken) is not long epoch)
                    return null;
                claims.Add(resource with { Epoch = epoch });
                continue;
            }
            var claim = await TryClaimLockedAsync(transaction, lease.Owner, resource, nextHash, observed, expires,
                lease.CompletionDeadline, cancellationToken);
            if (claim is null)
                return null;
            claims.Add(claim.Value);
        }

        if (expires <= await ReadTimeAsync(transaction, cancellationToken))
            return null;
        await transaction.CommitAsync(cancellationToken);
        return new(lease.Owner, nextToken, claims.AsReadOnly(), lease.Duration, lease.CompletionDeadline);
    }

    private static IEnumerable<ScheduledGovernanceClaimFence> NormalizeTargets(IReadOnlyCollection<ScheduledGovernanceClaimTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0 || targets.Any(t => string.IsNullOrWhiteSpace(t.ProjectId) ||
            t.ResourceId == Guid.Empty || !Enum.IsDefined(t.Kind)))
            throw new ArgumentException("Claims require one or more concrete authority resources.", nameof(targets));

        return targets.Select(t => new ScheduledGovernanceClaimFence(ProjectContext.IdentityKey(t.ProjectId), t.Kind, t.ResourceId, 0)).Distinct();
    }

    private static IOrderedEnumerable<ScheduledGovernanceClaimFence> SortFences(IEnumerable<ScheduledGovernanceClaimFence> resources) =>
        resources.OrderBy(t => t.ProjectKey, StringComparer.Ordinal).ThenBy(t => t.Kind).ThenBy(t => t.ResourceId);

    private static async Task<ScheduledGovernanceClaimFence?> TryClaimLockedAsync(
        NpgsqlTransaction transaction, ScheduledGovernanceClaimOwner owner, ScheduledGovernanceClaimFence resource, byte[] hash,
        DateTimeOffset observed, DateTimeOffset expires, DateTimeOffset deadline, CancellationToken cancellationToken)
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
        return await command.ExecuteScalarAsync(cancellationToken) is long epoch
            ? resource with { Epoch = epoch }
            : null;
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

    // The caller checks ACLs before claiming any raw material and supplies the same
    // Serializable transaction used for the original, evidence-guarded Insight mutation.
    internal async Task<ScheduledGovernanceClaimReceipt?> TryCompleteInsightAsync(
        NpgsqlTransaction transaction, ScheduledGovernanceResourceLease lease, ScheduledGovernanceInsightEffect effect,
        Func<CancellationToken, Task<ScheduledGovernanceClaimOutcome>> apply, CancellationToken cancellationToken,
        int? maxApplied = null)
    {
        if (transaction.IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("A guarded Insight effect requires its Serializable write transaction.");
        var key = CreateInsightKey(effect);
        var fence = lease.Fences.SingleOrDefault(t =>
            t.ProjectKey == key.ProjectKey && t.Kind == key.Kind && t.ResourceId == key.ResourceId);
        if (fence.Epoch <= 0 || lease.Fences.Count != 2 || !lease.Fences.Any(t => t.ProjectKey == key.ProjectKey &&
                t.Kind == ScheduledGovernanceResourceKind.MemoryItem && t.ResourceId == effect.EvidenceMemoryId))
            return null;

        var replay = await ReadInsightReceiptAsync(transaction, lease.Owner, effect, cancellationToken);
        if (replay is not null)
            return replay;

        if (!await TryLockForWriteAsync(transaction, lease, cancellationToken))
            return null;

        // The scheduled dispatcher holds the actor/run lock across this transaction.
        // Count durable effects, so a new Worker cannot acquire a fresh budget on replay.
        if (maxApplied is { } limit)
        {
            await using var applied = CreateEffectCommand(transaction, lease.Owner, key, effect, """
                SELECT count(*) FROM authority.scheduled_governance_claim_effects
                WHERE tenant_id = @tenant AND owner_user_id = @owner AND run_id = @run
                    AND request_hash = @request AND outcome = 1
                """);
            if (await applied.ExecuteScalarAsync(cancellationToken) is not long count || count >= limit)
                return null;
        }

        await using var completed = CreateEffectCommand(transaction, lease.Owner, key, effect, """
            SELECT EXISTS (
                SELECT 1 FROM authority.scheduled_governance_claim_effects
                WHERE tenant_id = @tenant AND project_key = @project AND resource_kind = @kind AND resource_id = @resource
                    AND source_version = @version AND intent = 1)
            """);
        if (await completed.ExecuteScalarAsync(cancellationToken) is not false)
            return null;

        await using var current = CreateTargetCommand(transaction, lease.Owner.TenantId, key, """
            SELECT updated_at FROM conversation_insights
            WHERE tenant_id = @tenant AND owner_user_id = @owner AND id = @resource
                AND public.project_identity_key(project_id) = @project
            """);
        current.Parameters.AddWithValue("owner", NpgsqlDbType.Uuid, lease.Owner.UserId);
        if (await current.ExecuteScalarAsync(cancellationToken) is not DateTime version ||
            version.Ticks != effect.ReviewedUpdatedAt.UtcTicks)
            return null;

        var outcome = await apply(cancellationToken);
        if (!Enum.IsDefined(outcome))
            throw new InvalidOperationException("The guarded Insight writer returned an unsupported outcome.");

        await using var insert = CreateEffectCommand(transaction, lease.Owner, key, effect, """
            INSERT INTO authority.scheduled_governance_claim_effects
                (id, tenant_id, project_key, resource_kind, resource_id, source_version, intent, evidence_resource_id,
                 run_id, request_hash, owner_user_id, fence, outcome, completed_at)
            VALUES (@id, @tenant, @project, @kind, @resource, @version, 1, @evidence,
                    @run, @request, @owner, @epoch, @outcome, clock_timestamp())
            RETURNING id, outcome, completed_at
            """);
        insert.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, Guid.NewGuid());
        insert.Parameters.AddWithValue("epoch", NpgsqlDbType.Bigint, fence.Epoch);
        insert.Parameters.AddWithValue("outcome", NpgsqlDbType.Smallint, (short)outcome);
        var receipt = await ReadReceiptAsync(insert, cancellationToken);
        if (receipt is null || !await UpdateLockedLeaseAsync(transaction, lease, null, cancellationToken))
            throw new InvalidOperationException("The Insight effect cannot commit without its current claim and receipt.");

        if (outcome == ScheduledGovernanceClaimOutcome.Applied)
        {
            await using var settle = CreateEffectCommand(transaction, lease.Owner, key, effect, """
                DELETE FROM authority.scheduled_governance_pending_insights
                WHERE tenant_id = @tenant AND owner_user_id = @owner AND project_key = @project
                    AND insight_id = @resource AND source_version = @version
                """);
            await settle.ExecuteNonQueryAsync(cancellationToken);
        }

        return receipt;
    }

    internal static async Task<ScheduledGovernanceClaimReceipt?> ReadInsightReceiptAsync(
        NpgsqlTransaction transaction, ScheduledGovernanceClaimOwner owner,
        ScheduledGovernanceInsightEffect effect, CancellationToken cancellationToken)
    {
        await using var command = CreateEffectCommand(transaction, owner, CreateInsightKey(effect), effect, """
            SELECT id, outcome, completed_at FROM authority.scheduled_governance_claim_effects
            WHERE tenant_id = @tenant AND project_key = @project AND resource_kind = @kind AND resource_id = @resource
                AND source_version = @version AND intent = 1 AND evidence_resource_id = @evidence AND run_id = @run
                AND owner_user_id = @owner AND request_hash = @request
            """);
        return await ReadReceiptAsync(command, cancellationToken);
    }

    internal async Task<ScheduledGovernanceClaimReceipt?> FindInsightReceiptAsync(
        ScheduledGovernanceClaimOwner owner, ScheduledGovernanceInsightEffect effect, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        return await ReadInsightReceiptAsync(transaction, owner, effect, cancellationToken);
    }

    internal async Task StageReviewedBatchAsync(
        IReadOnlyList<ScheduledGovernanceReviewedInsight> reviews, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await EnsureRequestIdentityAsync(transaction, reviews[0], cancellationToken);
        // Lock only matching current source rows, in the same order for each batch.
        // An effect racing this read either clears the enrollment in its write transaction
        // or changes the source before this SELECT can enroll the old version.
        foreach (var review in reviews.OrderBy(review => review.InsightId))
        {
            var effect = new ScheduledGovernanceInsightEffect(review.Evidence.ProjectId, review.InsightId,
                review.Evidence.MemoryId, review.Evidence.InsightUpdatedAt, review.RequestHash);
            var owner = new ScheduledGovernanceClaimOwner(review.TenantId, review.UserId, Guid.Empty, review.RunId);
            await using var enroll = CreateEffectCommand(transaction, owner, CreateInsightKey(effect), effect, """
                WITH current_source AS (
                    SELECT id FROM conversation_insights
                    WHERE tenant_id = @tenant AND owner_user_id = @owner AND id = @resource
                        AND public.project_identity_key(project_id) = @project
                        AND updated_at = @updated AND promotion_status = 'Deferred'
                        AND NOT EXISTS (
                            SELECT 1 FROM tenant_project_grants AS grant_row
                            WHERE grant_row.tenant_id = @tenant AND public.project_identity_key(grant_row.project_id) = @project
                                AND (NOT grant_row.can_read OR NOT grant_row.can_write))
                    FOR SHARE
                )
                INSERT INTO authority.scheduled_governance_pending_insights AS pending
                    (tenant_id, owner_user_id, project_key, insight_id, source_version)
                SELECT @tenant, @owner, @project, id, @version FROM current_source
                ON CONFLICT (tenant_id, owner_user_id, project_key, insight_id) DO UPDATE SET source_version = EXCLUDED.source_version
                WHERE pending.source_version IS DISTINCT FROM EXCLUDED.source_version
                """);
            enroll.Parameters.AddWithValue("updated", NpgsqlDbType.TimestampTz, review.Evidence.InsightUpdatedAt);
            await enroll.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    internal async Task<bool> WasInsightAppliedByAnotherRunAsync(
        ScheduledGovernanceClaimOwner owner, ScheduledGovernanceInsightEffect effect, CancellationToken cancellationToken)
    {
        var key = CreateInsightKey(effect);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await using var command = CreateEffectCommand(transaction, owner, key, effect, """
            SELECT EXISTS (
                SELECT 1 FROM authority.scheduled_governance_claim_effects AS settled
                WHERE settled.tenant_id = @tenant AND settled.owner_user_id = @owner
                    AND settled.project_key = @project AND settled.resource_kind = @kind
                    AND settled.resource_id = @resource AND settled.source_version = @version
                    AND settled.intent = 1 AND settled.outcome = 1 AND settled.run_id <> @run
                    AND NOT EXISTS (
                        SELECT 1 FROM tenant_project_grants AS grant_row
                        WHERE grant_row.tenant_id = @tenant AND public.project_identity_key(grant_row.project_id) = @project
                            AND (NOT grant_row.can_read OR NOT grant_row.can_write)))
            """);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    internal async Task<IReadOnlyList<ScheduledGovernancePendingInsight>> ReadPendingInsightsAsync(
        NpgsqlTransaction transaction, Guid tenantId, Guid userId, string projectId, CancellationToken cancellationToken,
        Guid? insightId = null)
    {
        await using var command = new NpgsqlCommand("""
            SELECT pending.insight_id, pending.source_version FROM authority.scheduled_governance_pending_insights AS pending
            WHERE pending.tenant_id = @tenant AND pending.owner_user_id = @owner AND pending.project_key = @project
                AND (@insight IS NULL OR pending.insight_id = @insight)
                AND NOT EXISTS (
                    SELECT 1 FROM tenant_project_grants AS grant_row
                    WHERE grant_row.tenant_id = @tenant AND public.project_identity_key(grant_row.project_id) = @project
                        AND NOT grant_row.can_read)
                AND NOT EXISTS (
                    SELECT 1 FROM authority.scheduled_governance_claim_effects AS settled
                    WHERE settled.tenant_id = pending.tenant_id AND settled.owner_user_id = pending.owner_user_id
                        AND settled.project_key = pending.project_key AND settled.resource_kind = 2
                        AND settled.resource_id = pending.insight_id AND settled.source_version = pending.source_version
                        AND settled.intent = 1 AND settled.outcome = 1)
            ORDER BY pending.insight_id
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Uuid, tenantId);
        command.Parameters.AddWithValue("owner", NpgsqlDbType.Uuid, userId);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Text, ProjectContext.IdentityKey(projectId));
        command.Parameters.AddWithValue("insight", NpgsqlDbType.Uuid, (object?)insightId ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<ScheduledGovernancePendingInsight>();
        while (await reader.ReadAsync(cancellationToken))
            items.Add(new(reader.GetGuid(0), new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero)));

        return items;
    }

    internal static async Task EnsureRequestIdentityAsync(
        NpgsqlTransaction transaction, ScheduledGovernanceReviewedInsight review, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO authority.scheduled_governance_claim_requests (tenant_id, owner_user_id, run_id, snapshot_hash, request_hash)
            VALUES (@tenant, @owner, @run, @snapshot, @request) ON CONFLICT DO NOTHING
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Uuid, review.TenantId);
        command.Parameters.AddWithValue("owner", NpgsqlDbType.Uuid, review.UserId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Text, review.RunId);
        command.Parameters.AddWithValue("snapshot", NpgsqlDbType.Text, review.SnapshotHash);
        command.Parameters.AddWithValue("request", NpgsqlDbType.Text, review.RequestHash);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 1)
            return;

        command.CommandText = """
            SELECT request_hash FROM authority.scheduled_governance_claim_requests
            WHERE tenant_id = @tenant AND owner_user_id = @owner AND run_id = @run AND snapshot_hash = @snapshot
            """;
        var recorded = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (!string.Equals(recorded, review.RequestHash, StringComparison.Ordinal))
            throw new GovernanceBatchException(GovernanceBatchErrorCode.ReplayPayloadMismatch,
                "Scheduled Insight dispatch payload differs from the one already bound to this review snapshot.");
    }

    private static ScheduledGovernanceClaimFence CreateInsightKey(ScheduledGovernanceInsightEffect effect)
    {
        if (string.IsNullOrWhiteSpace(effect.ProjectId) || effect.InsightId == Guid.Empty || effect.EvidenceMemoryId == Guid.Empty ||
            effect.ReviewedUpdatedAt.UtcTicks <= 0 || effect.RequestHash is not { Length: 64 } ||
            !effect.RequestHash.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("A guarded Insight effect requires an exact scope, version and request hash.", nameof(effect));

        return new(ProjectContext.IdentityKey(effect.ProjectId), ScheduledGovernanceResourceKind.ConversationInsight, effect.InsightId, 0);
    }

    private static NpgsqlCommand CreateEffectCommand(NpgsqlTransaction transaction, ScheduledGovernanceClaimOwner owner,
        ScheduledGovernanceClaimFence target, ScheduledGovernanceInsightEffect effect, string sql)
    {
        var command = CreateTargetCommand(transaction, owner.TenantId, target, sql);
        command.Parameters.AddWithValue("owner", NpgsqlDbType.Uuid, owner.UserId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Text, owner.RunId);
        command.Parameters.AddWithValue("evidence", NpgsqlDbType.Uuid, effect.EvidenceMemoryId);
        command.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, effect.ReviewedUpdatedAt.UtcTicks);
        command.Parameters.AddWithValue("request", NpgsqlDbType.Text, effect.RequestHash);
        return command;
    }

    private static async Task<ScheduledGovernanceClaimReceipt?> ReadReceiptAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetGuid(0), (ScheduledGovernanceClaimOutcome)reader.GetInt16(1), new DateTimeOffset(reader.GetDateTime(2)))
            : null;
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
        if (!await UpdateLockedLeaseAsync(transaction, lease, release ? null : expiration, cancellationToken))
            return false;

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task<bool> UpdateLockedLeaseAsync(
        NpgsqlTransaction transaction, ScheduledGovernanceResourceLease lease, DateTimeOffset? expiration, CancellationToken cancellationToken)
    {
        var hash = lease.HashToken();
        var update = expiration is null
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
            if (expiration.HasValue)
                command.Parameters.AddWithValue("expires", NpgsqlDbType.TimestampTz, expiration.Value);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                return false;
        }

        return true;
    }

    private const string CurrentClaimPredicate = """
        tenant_id = @tenant AND project_key = @project AND resource_kind = @kind AND resource_id = @resource
        AND fence = @epoch AND owner_user_id = @owner AND worker_id = @worker AND run_id = @run
        AND token_hash = @token_hash AND expires_at > clock_timestamp()
        """;

    internal static async Task<bool> TryLockAsync(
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
