using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Memory.Infrastructure;

public sealed partial class MemoryDbContext
{
    public Task<string[]> GetTenantBackgroundRunProjectIdsAsync(Guid tenantId, CancellationToken cancellationToken)
        => Database.IsNpgsql()
            ? Database.SqlQueryRaw<string>(TenantBackgroundRunProjectsSql, new NpgsqlParameter<Guid>("tenant", tenantId))
                .ToArrayAsync(cancellationToken)
            : PlatformBackgroundRuns.AsNoTracking().Where(run => run.TenantId == tenantId)
                .Select(run => run.ProjectId).Distinct().ToArrayAsync(cancellationToken);

    // Each step seeks the first strictly greater raw project ID using the existing
    // (tenant_id, project_id, ...) index, skipping repeated history for the previous ID.
    private const string TenantBackgroundRunProjectsSql = """
        WITH RECURSIVE projects(project_id) AS (
            (
                SELECT run.project_id
                FROM authority.background_runs AS run
                WHERE run.tenant_id = @tenant
                ORDER BY run.project_id
                LIMIT 1
            )
            UNION ALL
            SELECT next_project.project_id
            FROM projects AS previous
            CROSS JOIN LATERAL (
                SELECT run.project_id
                FROM authority.background_runs AS run
                WHERE run.tenant_id = @tenant AND run.project_id > previous.project_id
                ORDER BY run.project_id
                LIMIT 1
            ) AS next_project
        )
        SELECT project_id AS "Value" FROM projects
        """;
}
