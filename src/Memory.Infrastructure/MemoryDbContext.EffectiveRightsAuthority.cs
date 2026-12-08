using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Memory.Infrastructure;

public sealed partial class MemoryDbContext
{
    public async Task<EffectiveRightsAuthoritySnapshot> ReadEffectiveRightsAuthorityAsync(
        string projectId, string principalId, IReadOnlyList<string> rights, Guid? tenantId, Guid? ownerUserId,
        CancellationToken cancellationToken)
    {
        var rows = await Database.SqlQueryRaw<EffectiveRightsAuthorityRow>(
            EffectiveRightsAuthoritySql,
            new NpgsqlParameter<string>("project", projectId),
            new NpgsqlParameter<string>("principalKey", ProjectContext.IdentityKey(principalId)),
            new NpgsqlParameter<string[]>("rightKeys", ProjectContext.IdentityKeys(rights.Where(right => !string.IsNullOrWhiteSpace(right)))),
            new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = (object?)tenantId ?? DBNull.Value },
            new NpgsqlParameter("owner", NpgsqlDbType.Uuid) { Value = (object?)ownerUserId ?? DBNull.Value })
            .ToArrayAsync(cancellationToken);

        var edges = rows.Where(row => row.Kind == "Edge")
            .Select(row => new AuthorizationTopologyEdge(row.ProjectId, row.ChildProjectId!, row.Dimension!, true, row.Revision))
            .ToArray();
        var rules = rows.Where(row => row.Kind is "Policy" or "Grant")
            .Select(row => new AuthorizationRule(
                row.ProjectId, row.PrincipalId!, row.Right!, Enum.Parse<AuthorizationEffect>(row.Effect!),
                row.Kind == "Policy" ? AuthorizationRuleSource.PolicyDerived : AuthorizationRuleSource.ExplicitGrant,
                row.EvidenceRef!, row.ResourceType, row.ResourceId))
            .ToArray();
        var generation = rows.Single(row => row.Kind == "Generation");
        var revisions = new SecurityRevisionVector(
            generation.TopologyRevision, generation.PolicyRevision, generation.GrantRevision, generation.TagRevision);
        return new EffectiveRightsAuthoritySnapshot(edges, rules, revisions)
        {
            AuthorityStamp = generation.AuthorityStamp ?? throw new InvalidOperationException("Effective rights authority identity is missing.")
        };
    }

    internal async Task<IReadOnlyDictionary<EffectiveRightsRevisionScope, EffectiveRightsAuthorityGeneration>> ReadEffectiveRightsGenerationsAsync(
        IReadOnlyList<EffectiveRightsRevisionScope> scopes, CancellationToken cancellationToken)
    {
        var rows = await Database.SqlQueryRaw<EffectiveRightsGenerationRow>(
            EffectiveRightsGenerationsSql,
            new NpgsqlParameter<string[]>("projects", scopes.Select(scope => scope.ProjectKey).ToArray()),
            new NpgsqlParameter<Guid?[]>("tenants", scopes.Select(scope => scope.TenantId).ToArray()) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid },
            new NpgsqlParameter<Guid?[]>("owners", scopes.Select(scope => scope.OwnerUserId).ToArray()) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid })
            .ToArrayAsync(cancellationToken);

        return rows.ToDictionary(row => scopes[checked((int)row.BatchIndex - 1)], row =>
            new EffectiveRightsAuthorityGeneration(
                new SecurityRevisionVector(row.TopologyRevision, row.PolicyRevision, row.GrantRevision, row.TagRevision),
                row.AuthorityStamp ?? throw new InvalidOperationException("Effective rights reconciliation identity is missing.")));
    }

    // Both readers use the same scoped rows and ordering. Keep the public sums for callers,
    // and distinguish the individual revision rows and ancestors even when no revision exists.
    private const string EffectiveRightsGenerationProjection = """
        COALESCE(SUM(revision.topology_revision), 0)::bigint AS "TopologyRevision",
        COALESCE(SUM(revision.policy_revision), 0)::bigint AS "PolicyRevision",
        COALESCE(SUM(revision.grant_revision), 0)::bigint AS "GrantRevision",
        COALESCE(SUM(revision.tag_revision), 0)::bigint AS "TagRevision",
        encode(sha256(convert_to(jsonb_agg(
            jsonb_build_array(ancestor.project_key, ancestor.tenant_id, ancestor.owner_user_id,
                revision.id, revision.tenant_id, revision.owner_user_id,
                revision.topology_revision, revision.policy_revision, revision.grant_revision, revision.tag_revision)
            ORDER BY ancestor.project_key COLLATE "C", revision.id)::text, 'UTF8')), 'hex') AS "AuthorityStamp"
        """;

    private const string EffectiveRightsGenerationSource = """
        FROM authority_scope ancestor
        LEFT JOIN project_security_revisions revision ON public.project_identity_key(revision.project_id) = ancestor.project_key
          AND (ancestor.tenant_id IS NULL OR (revision.tenant_id = ancestor.tenant_id AND
              (ancestor.owner_user_id IS NULL OR revision.owner_user_id = ancestor.owner_user_id)))
        """;

    // UNION keeps a shared ancestor or cyclic edge from counting the same project twice.
    private static readonly string EffectiveRightsGenerationsSql = $$"""
        WITH RECURSIVE requested AS (
            SELECT *
            FROM unnest(@projects, @tenants, @owners) WITH ORDINALITY AS input(project_key, tenant_id, owner_user_id, batch_index)
        ),
        authority_scope(batch_index, tenant_id, owner_user_id, project_key) AS (
            SELECT batch_index, tenant_id, owner_user_id, project_key
            FROM requested
            UNION
            SELECT ancestor.batch_index, ancestor.tenant_id, ancestor.owner_user_id,
                   public.project_identity_key(edge.parent_project_id)
            FROM authority_scope ancestor
            JOIN project_hierarchies edge ON public.project_identity_key(edge.child_project_id) = ancestor.project_key
              AND edge.authorization_inheritable
              AND (ancestor.tenant_id IS NULL OR (edge.tenant_id = ancestor.tenant_id AND
                  (ancestor.owner_user_id IS NULL OR edge.owner_user_id = ancestor.owner_user_id)))
        )
        SELECT ancestor.batch_index AS "BatchIndex", {{EffectiveRightsGenerationProjection}}
        {{EffectiveRightsGenerationSource}}
        GROUP BY ancestor.batch_index
        """;

    // UNION deduplicates ancestor keys so traversal terminates on a cycle. Return all reachable
    // inheritable edges, including closing edges, for the evaluator's existing fail-closed check.
    // Folded principal/right values only select candidates. The evaluator compares the original
    // identifiers before applying an authorization rule.
    private static readonly string EffectiveRightsAuthoritySql = $$"""
        WITH RECURSIVE scoped_edges AS (
            SELECT parent_project_id, child_project_id, dimension, revision,
                   public.project_identity_key(parent_project_id) AS parent_key,
                   public.project_identity_key(child_project_id) AS child_key
            FROM project_hierarchies
            WHERE authorization_inheritable
              AND (@tenant IS NULL OR (tenant_id = @tenant AND (@owner IS NULL OR owner_user_id = @owner)))
        ),
        ancestors(project_key) AS (
            SELECT public.project_identity_key(@project)
            UNION
            SELECT edge.parent_key
            FROM scoped_edges edge
            JOIN ancestors ancestor ON edge.child_key = ancestor.project_key
        ),
        authority_scope AS (
            SELECT project_key, @tenant AS tenant_id, @owner AS owner_user_id FROM ancestors
        ),
        authority_generation AS (
            SELECT {{EffectiveRightsGenerationProjection}}
            {{EffectiveRightsGenerationSource}}
        ),
        rules AS (
            SELECT 'Policy' AS kind, project_id, principal_id, right_key, effect, evidence_ref,
                   resource_type, resource_id, tenant_id, owner_user_id
            FROM project_authorization_policies
            UNION ALL
            SELECT 'Grant', project_id, principal_id, right_key, effect, evidence_ref,
                   resource_type, resource_id, tenant_id, owner_user_id
            FROM project_explicit_grants
        )
        SELECT 'Edge' AS "Kind", edge.parent_project_id AS "ProjectId",
               edge.child_project_id AS "ChildProjectId", edge.dimension AS "Dimension", edge.revision AS "Revision",
               NULL::text AS "PrincipalId", NULL::text AS "Right", NULL::text AS "Effect", NULL::text AS "EvidenceRef",
               NULL::text AS "ResourceType", NULL::text AS "ResourceId", 0::bigint AS "TopologyRevision",
               0::bigint AS "PolicyRevision", 0::bigint AS "GrantRevision", 0::bigint AS "TagRevision", NULL::text AS "AuthorityStamp"
        FROM scoped_edges edge
        JOIN ancestors ancestor ON edge.child_key = ancestor.project_key
        UNION ALL
        SELECT rule.kind, rule.project_id, NULL, NULL, 0,
               rule.principal_id, rule.right_key, rule.effect, rule.evidence_ref, rule.resource_type, rule.resource_id,
               0, 0, 0, 0, NULL
        FROM rules rule
        JOIN ancestors ancestor ON public.project_identity_key(rule.project_id) = ancestor.project_key
        WHERE (@tenant IS NULL OR (rule.tenant_id = @tenant AND (@owner IS NULL OR rule.owner_user_id = @owner)))
          AND (public.project_identity_key(rule.principal_id) = @principalKey OR rule.principal_id = '*')
          AND public.project_identity_key(rule.right_key) = ANY (@rightKeys)
        UNION ALL
        SELECT 'Generation', '', NULL, NULL, 0, NULL, NULL, NULL, NULL, NULL, NULL,
               "TopologyRevision", "PolicyRevision", "GrantRevision", "TagRevision", "AuthorityStamp"
        FROM authority_generation
        """;

    private sealed class EffectiveRightsAuthorityRow
    {
        public string Kind { get; set; } = string.Empty;
        public string ProjectId { get; set; } = string.Empty;
        public string? ChildProjectId { get; set; }
        public string? Dimension { get; set; }
        public long Revision { get; set; }
        public string? PrincipalId { get; set; }
        public string? Right { get; set; }
        public string? Effect { get; set; }
        public string? EvidenceRef { get; set; }
        public string? ResourceType { get; set; }
        public string? ResourceId { get; set; }
        public long TopologyRevision { get; set; }
        public long PolicyRevision { get; set; }
        public long GrantRevision { get; set; }

        public long TagRevision { get; set; }
        public string? AuthorityStamp { get; set; }
    }

    private sealed class EffectiveRightsGenerationRow
    {
        public long BatchIndex { get; set; }
        public long TopologyRevision { get; set; }
        public long PolicyRevision { get; set; }
        public long GrantRevision { get; set; }

        public long TagRevision { get; set; }
        public string? AuthorityStamp { get; set; }
    }
}
