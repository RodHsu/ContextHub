using Memory.Application;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Memory.Infrastructure;

public sealed partial class MemoryDbContext : IManagedFileUsageStore
{
    async Task<ManagedFileUsageResult> IManagedFileUsageStore.ReadAsync(
        Guid tenantId, string? projectKey, string[] allowedProjectKeys, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rows = await Database.SqlQueryRaw<ManagedFileUsageResult>(
            ManagedFileUsageSql,
            new NpgsqlParameter<Guid>("tenant", tenantId),
            new NpgsqlParameter("project", NpgsqlDbType.Text) { Value = (object?)projectKey ?? DBNull.Value },
            new NpgsqlParameter<string[]>("allowed_projects", allowedProjectKeys),
            new NpgsqlParameter<DateTimeOffset>("now", now))
            .ToArrayAsync(cancellationToken);
        return rows.Single();
    }

    // Separate aggregates keep repeated version links and deletion tickets from inflating object totals.
    private const string ManagedFileUsageSql = """
        WITH scoped_objects AS (
            SELECT id, tenant_id, owner_user_id, public.project_identity_key(project_id) AS project_key,
                   state, plaintext_length, encryption_generation, tombstoned_at
            FROM managed_objects
            WHERE tenant_id = @tenant AND security_domain = 'ManagedFile'
              AND (@project IS NULL OR public.project_identity_key(project_id) = @project)
              AND (cardinality(@allowed_projects) = 0 OR public.project_identity_key(project_id) = ANY(@allowed_projects))
        ),
        scoped_versions AS (
            SELECT o.id AS object_id, a.id AS asset_id, a.state AS asset_state, a.deleted_at, v.lifecycle, o.plaintext_length,
                   a.project_id IS NULL AS unassigned
            FROM scoped_objects o
            JOIN file_versions v ON v.managed_object_id = o.id
            JOIN file_assets a ON a.id = v.file_asset_id
                 AND a.tenant_id = o.tenant_id AND a.owner_user_id IS NOT DISTINCT FROM o.owner_user_id
                 AND (a.project_id IS NULL OR public.project_identity_key(a.project_id) = o.project_key)
        ),
        deletion_flags AS (
            SELECT o.id,
                   bool_or(o.state <> 'Tombstoned' AND d.state = 'PhysicalDeletePending' AND d.primary_deleted_at IS NULL) AS pending,
                   bool_or(o.state = 'Tombstoned' AND o.tombstoned_at <= @now
                       AND d.state IN ('PrimaryDeleted', 'BackupRetentionPending', 'FullyExpired', 'Verified')
                       AND d.primary_deleted_at <= @now) AS confirmed
            FROM scoped_objects o
            JOIN file_deletion_records d ON d.managed_object_id = o.id
            WHERE EXISTS (SELECT 1 FROM scoped_versions v WHERE v.object_id = o.id AND v.asset_id = d.file_asset_id)
            GROUP BY o.id
        ),
        object_totals AS (
            SELECT count(*) FILTER (WHERE o.state = 'Ready') AS "ReadyObjectCount",
                   coalesce(sum(o.plaintext_length) FILTER (WHERE o.state = 'Ready'), 0)::bigint AS "ReadyObjectPlaintextBytes",
                   count(*) FILTER (WHERE d.pending) AS "PendingPrimaryDeletionObjectCount",
                   coalesce(sum(o.plaintext_length) FILTER (WHERE d.pending), 0)::bigint AS "PendingPrimaryDeletionPlaintextBytes",
                   count(*) FILTER (WHERE d.confirmed) AS "PrimaryDeletedObjectCount",
                   coalesce(sum(o.plaintext_length) FILTER (WHERE d.confirmed), 0)::bigint AS "PrimaryDeletedPlaintextBytes"
            FROM scoped_objects o
            LEFT JOIN deletion_flags d ON d.id = o.id
        ),
        version_totals AS (
            SELECT count(*) AS "LiveVersionCount",
                   coalesce(sum(plaintext_length), 0)::bigint AS "LiveVersionLogicalBytes"
            FROM scoped_versions
            WHERE NOT unassigned AND asset_state <> 'LogicalDeleted' AND deleted_at IS NULL
              AND lifecycle NOT IN ('PendingUpload', 'LogicalDeleted')
        ),
        upload_totals AS (
            SELECT count(*) AS "ActiveUploadCount",
                   coalesce(sum(s.max_bytes), 0)::bigint AS "ActiveUploadDeclaredBytes",
                   coalesce(sum(s.used_bytes), 0)::bigint AS "ActiveUploadReceivedBytes"
            FROM scoped_objects o
            JOIN managed_transfer_sessions s ON s.managed_object_id = o.id AND s.tenant_id = o.tenant_id
                 AND s.owner_user_id IS NOT DISTINCT FROM o.owner_user_id
                 AND public.project_identity_key(s.project_id) = o.project_key
                 AND s.encryption_generation = o.encryption_generation
            WHERE o.state = 'Staged' AND s.operation = 'Upload' AND s.state = 'Active' AND s.expires_at > @now
              AND NOT EXISTS (SELECT 1 FROM managed_object_reclaim_claims c WHERE c.managed_object_id = o.id)
        )
        SELECT * FROM object_totals CROSS JOIN version_totals CROSS JOIN upload_totals
        """;
}
