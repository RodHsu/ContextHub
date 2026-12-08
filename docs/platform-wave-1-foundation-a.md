# Platform Wave 1 — Foundation A

## Authority and scope

This foundation implements the frozen topology, authorization, revision, and canonical-tag primitives for Work Item `c4d248ab-d392-4b5c-a7eb-7f36ffaf6169`. It does not introduce Foundation B storage, Managed Files, Secrets, a tag-governance dashboard, or any breaking Artifact API change.

## Topology and authorization contract

- `project_hierarchies` remains a multi-parent DAG. `dimension` distinguishes existing discussion relationships from future dimensions.
- Only an edge with `authorization_inheritable = true` participates in authorization. Migration `045` marks every existing edge as `dimension = discussion` and non-inheritable, so hierarchy meaning is never inferred from a project name or an existing relation.
- Mutations use monotonically increasing revisions and reject stale expected revisions. A cycle causes evaluation to fail closed.
- Every legal authorization-inheritable parent path participates. For each requested right, the nearest ancestor with a defined rule on each path is selected. Those path results are unioned, with Deny winning within the inherited tier.
- A target Project rule replaces inherited results for that right. A Resource/File rule replaces the target Project result. Rights without any applicable rule are denied.
- `PolicyDerived` rules are input to every evaluation and are not materialized as effective rights. `ExplicitGrant` is persisted independently. Every decision includes its selected tier, evidence references, and an explanation.
- Break-glass is deliberately not represented as an ordinary rule source. It remains a separate high-risk authority path.

## Read-only topology impact preview

Use `GET /api/projects/hierarchy/impact-preview/edges?childProjectId=Child` to list the caller's authorization-inheritable edges for one explicit child. The page includes the edge identifiers and revisions, `limit`, `offset`, and `hasMore`. The default limit is 25, the maximum is 50, and the offset is bounded to 10,000. The server filters tenant, owner, and readable parent projects before paging. The route requires the same scopes and writable child as the exact edge lookup.

Use `GET /api/projects/hierarchy/impact-preview/edge` with the three query parameters `parentProjectId`, `childProjectId`, and `dimension` to look up one existing authorization-inheritable edge. Project IDs use normal project identity matching. The dimension uses exact case. The response contains those three identifiers and `revision`.

Pass those identifiers, the returned revision as `expectedRevision`, and up to eight explicit rights to `POST /api/projects/hierarchy/impact-preview`. The preview shows the caller's project-level decisions before and after a simulated edge disable. If the preview returns `409` with `StaleReadVersion`, refresh the revision before requesting a new preview.

Both endpoints require `memory:read` and `memory:write`, parent read access, and child write access. They read the caller's tenant and owner scope, return the same empty `404` for missing and inaccessible edges, and send `Cache-Control: no-store`.

Use `POST /api/projects/hierarchy/impact-preview/coverage` for a bounded whole-scope analysis of disabling a caller-owned edge. Supply `parentProjectId`, `childProjectId`, `dimension`, and the exact `expectedRevision`. The route requires an interactive Owner or Admin, an unrestricted project scope, and both memory scopes. It returns the edge revision and two sets of counts, one for owner-scoped evaluation and one for tenant-wide evaluation. No project or principal inventory appears in the response.

For each scope the analysis inspects the child and its inheriting descendants, including alternative ancestor paths. It compares project-level decisions for the applicable rights, named rule principals and the wildcard-only case. Grants and revocations count changed decision classes. An explicit resource rule has the same precedence and effect before and after the edge change. Other resources follow the project-level decision. Missing edges return `404`, stale revisions return `409`, and an incomplete or over-budget analysis returns `503` without counts. The route is read-only and sends `Cache-Control: no-store`.

For a valid interactive session, the coverage response includes `previewToken` and `previewExpiresAt`. Submit the same edge coordinates and `expectedRevision`, together with the token, to `POST /api/projects/hierarchy/impact-preview/apply` to disable that edge. The token is valid for ten minutes and is bound to the tenant, owner, session, edge and authority snapshot. The apply route checks the snapshot under the authority write lock. A stale or expired token, changed authority, or repeat submission after success returns `409`. A successful result contains the new edge revision, its inheritance flag and the committed `auditId`.

In Dashboard Project Tree, eligible owners and administrators can select an inheritable relationship and open its full impact review. The confirmation identifies the parent and child, dimension, reviewed revision, owner and tenant decision counts, and preview expiry. Confirming sends one apply request from the same Dashboard sign-in session. Older Dashboard sessions can establish that binding by signing in again. After a verified result, the panel shows the committed audit ID and refreshes the relationship list. If apply cannot be confirmed, reload the list and obtain a new preview before attempting another change.

Legacy discussion updates manage non-inheritable edges. They preserve authorization-inheritable edges in the discussion dimension.

## Correctness model

`ProjectSecurityRevision` separates topology, policy, explicit-grant, and tag revisions. Request-time evaluation and periodic reconciliation use the same internal authority fingerprint from PostgreSQL. It includes the ordered, scoped ancestor keys and their exact revision rows. An ancestor without a revision row remains part of that identity. API results continue to expose the four aggregate revisions. Mutators must perform expected-revision checks, increment only the affected revision, then precisely invalidate affected project keys. Request-time evaluation rejects invalid revision values and cycles. Each API, ChatGPT gateway, and worker replica checks up to 64 local cache entries per minute against the same PostgreSQL revision authority. The check evicts outdated entries within their original authority scope. Request-time reads remain authoritative.

The administrator cache monitoring panel reports successful authority reads, failed batches, and skips for empty local caches. These counters use the existing complete-minute monitoring window and process boot records. A skip performs no database query, and host shutdown cancellation does not count as a failure. The series contains no project or principal identifiers. Missing samples leave reconciliation activity unknown for that interval.

Effective-rights reads and topology previews use the same folded principal and right keys to select candidate rules. The evaluator applies ordinal case-insensitive comparisons to their original values. Cache identity retains the original displayed project and principal spelling and the boundaries of each requested right. Reordering the same rights can reuse a cached decision.

Topology, sharing policy, and explicit grant writes use the same transaction lock to order authority changes and revision updates. A rule ID belongs to its original project. A change to the project uses a separate rule identity.

The existing authority outbox holds the committed change for each topology edge, sharing policy, and explicit grant. An edge event uses the persisted edge ID, the child project, the new edge revision, and the previous and current authorization-inheritable flags. Its payload omits the parent project, the raw dimension, and identity or policy evidence. A failed revision check or rolled-back write leaves no committed outbox event.

## Canonical tag base

The persisted base consists of `CanonicalTagDefinition`, `CanonicalTagAlias`, `CanonicalTagRelation`, `CanonicalTagBinding`, and `CanonicalTagSuggestion`.

- Definitions and aliases have normalized, project-scoped uniqueness; concurrent alias collisions fail at the database boundary.
- Suggestions are a separate review object and cannot directly create a canonical definition.
- Resolution supports canonical, alias, normalized lexical, and semantic-candidate scoring.
- Authorized resource keys are applied as a hard filter before binding ranking. Unauthorized bindings are never returned, including through counts.
- Tag results contain no authorization decision and cannot grant a right.

## Production topology migration dry-run

Read-only inventory on 2026-09-21 covered all 27 accessible projects and 18 configured relationships. The graph contains the existing `Vital -> Vital_AirMeet -> component` paths, direct `Vital -> component` paths, and `WJCY -> WJCY_*` relationships. It has no cycle or dangling edge in the accessible project set.

The migration result is deterministic and non-destructive:

- 18 existing relationships remain present.
- 18 become `dimension = discussion`, `authorization_inheritable = false`, `revision = 1`.
- 0 are inferred as authorization-inheritable.
- Existing multi-parent relationships remain intact.
- No project-name heuristic, relation deletion, or authority inference is performed.

Any future decision to make one of those relations authorization-inheritable requires an explicit, revision-checked mutation and cycle validation.
