# ContextHub MCP Usage Guide

This guide explains how agents and developers should use ContextHub through MCP.

## Recovering a blocked execution

An execution in `Blocked` still occupies its work item. A manager may call
`agent_execution_cancel` with the execution UUID, a reason, bounded evidence
references, and an idempotency key before preparing a replacement package.
The operation requires Admin or `AgentExecutionsManage`, plus project write
authority. It preserves the immutable package, execution events, and audit;
it never deletes or completes the business work item. Lease holders must use
the regular lease lifecycle; cancellation is a management operation.

After cancellation, read back `Cancelled` and the released lease, then
`Prepare` and `Claim` the replacement with its current authority and allowed
actions. Do not reuse a cancelled lease or infer business acceptance from
successful execution recovery. The tool is available on the backend and
restricted General surfaces, and is absent from the four-tool Automation
surface. Publishing it does not grant ordinary agents management authority.

For execution-time Skill discovery, use `skills_search_for_execution` at startup, optionally perform bounded evidence-driven re-search after `skills_resolution_feedback`, then pin exact versions with `skills_select_for_execution`. `skill_version_get` and `skill_version_materialize` require the selected `contentHash`; revoked versions fail closed. Record invocation evidence and call `skills_materialization_cleanup` at execution termination. See [Agent Skills](agent-skills.md).

ContextHub is not a prompt dump. It is a structured knowledge system that lets an agent retrieve and write durable context when that context has real future value.

## Endpoints

| Endpoint | Audience | Purpose |
| --- | --- | --- |
| `/mcp` | trusted coding agents and internal automation | Full ContextHub MCP tools |
| `/mcp-chat` | chat agents and custom assistants | Restricted gateway with OAuth/OIDC, allowlists, audit, rate limits, and proposal-gated writes |
| `/mcp-automation` | Scheduled Governance Automation only | Four-tool least-privilege gateway with full server-side review, fixed reversible execution, and receipt recovery; no irreversible deletion authority |

Use your own hostname in remote configurations:

```text
https://context-hub.example.com/mcp
https://context-hub.example.com/mcp-chat
```

Scheduled Governance uses a separate connector URL and must never fall back to the general connector:

```text
https://context-hub.example.com/mcp-automation
```

Its OAuth token must include `governance:scheduled`, which can be authorized only by a current active ContextHub tenant Owner or Admin. Authorization-code exchange and refresh rotation revalidate that role so demotion or deactivation fails closed; Member accounts remain usable on the general surface but cannot obtain automation authority. The connector exposes only `scheduled_governance_contract_get`, `scheduled_governance_review`, `scheduled_governance_execute`, and `scheduled_governance_run_get`. Call review with a fresh `governanceRunId`; obey the returned server decision. Call execute only for `ReversibleExecutionRequired`. If the execution response is lost, read back the same run with `includeReliabilityHistory: false`. Stop when the original batch outcome remains unknown. Receipt read-back is always structured: `runExists=false` and `received=false` means the current connected ContextHub user has no receipt for that run, while a received `Running`, `Failed`, `Stopped`, or `Completed` receipt proves handler entry and supports outcome recovery. `NoOpConverged` is a valid successful run with zero mutation. `HumanDecisionOnly` and `CoverageIncomplete` stop unattended execution. Never switch to `/mcp-chat`, explicit ProjectIds, REST, DB, or admin endpoints to bypass a stop decision. The gateway may grant its internal application actor read-only access to the user's governance preferences because full review consumes them; this does not add `preferences:read` to the OAuth metadata or expose preference tools.

Scheduled review records observations and evidence for the execution decision. Existing human-decision and host-blocked dispositions remain in effect. A low-risk Deferred insight with new, exact, current durable evidence can appear as a reversible candidate. Execute verifies the evidence recorded by Review and revalidates it before applying the disposition. Retention review can revoke an existing deletion deadline when it observes a blocker. A later authorized revalidation starts a full grace period.

Receipt reads and initial Review replay use the actor's current project read grants. If a run remains readable but its optional reliability history includes an inaccessible project, the response returns the receipt with no reliability summary. The gate is not recalculated from a partial history.

The version 1.6 `currentReceiptProofOnly: true` option on `scheduled_governance_run_get` evaluates the same authorized history and returns a single `currentReceiptEvidence` observation alongside the receipt. Use it only when the server advertises the option. The default remains false. Combining it with `includeReliabilityHistory: false` is invalid. Both existing modes omit the new field.

The observation must match both receipt ID and run ID uniquely and carry all eleven proof pairs. Missing history, invalid lineage, replay or ambiguous evidence leaves the observation absent and the proof maps empty. An absent observation cannot establish a successful proof. This mode omits the reliability window and cannot certify the natural-run gate. It reduces response size while retaining the cost of reading history.

`coverageComplete` applies to the datasets in the Scheduled review. General `knowledge_review.governanceCoverage` exposes per-surface counts, including `proposalCoverage` for visible Pending proposals. Artifact coverage counts Artifact Memory records. A duplicate file reference must match both the logical file ID and version ID. Managed File bytes, version inventory and DLP, tag registry and bindings, Secrets and connection profile or lease inventories, and AgentExecution records have their own authorities and are outside the Scheduled coverage counts.

When publishing a FileReference with both `externalKey` and `sourceRef` omitted, the generated identity includes the logical file and version IDs. An existing legacy default reference is reused if its stored pin matches. Supply an explicit key or source reference when you intend to update an existing Artifact across file versions.

Artifact reconciliation requires an active authority in the same project and owner scope at execution time. Competing governance runs check the same Artifact rows under one transaction, so an already completed archive is recorded as a no-op.

The Work Item proposal dispatch ledger (`work_item_proposal_operations`) retains dispatch and terminal evidence outside that coverage, including after a proposal stops being Pending. Use the original proposal workflow to recover a `Dispatched` operation from its exact bound edit receipt. If the receipt is unavailable, the outcome remains unknown and the recovery path leaves the operation in `Dispatched`. See [Work Item proposal recovery](work-item-proposal-recovery.md#boundaries-and-rollout) for account export and backup boundaries.

When an item outcome is unknown, execute returns `succeeded=false` and `stoppedReason=UnknownResult` if the response reaches the caller. Until a newer review establishes its own decision, the receipt returns `status=Stopped`, `terminal=true`, `decision=null`, and `outcome=UnknownResult`. Preserve the receipt and stop unattended execution for that run.

If the generic review has committed and the Scheduled decision is still missing, `scheduled_governance_run_get` returns `status=Running`, `terminal=false`, `decision=null`, and `outcome=DecisionProjectionPending`. Read back the same run before retrying. If the prior call ended before committing a decision, retry the same review request with its original `governanceRunId` and `isReReview` value. When an initial review retry matches the committed review evidence, it retains the original exception delta while finishing the decision. Wait for the persisted Scheduled decision before interpreting convergence or calling execute.

Once the initial Scheduled decision has committed, repeating its Review request on the bound runtime returns the original decision, snapshot, and exception delta from the receipt. The original decision remains tied to its snapshot. Use `scheduled_governance_run_get` to read current execution or re-review status. A new runtime requires a fresh run ID.

The dedicated review and executor share a lock for each tenant, owner, and run. A second review waits for the current review or batch to release that lock. A review cancelled while waiting leaves the active run's receipts intact.

When the connected actor has no receipt for the requested run, `run_get` returns `NotReceived` without computing reliability history. This result describes the lookup at that moment. For a received run, the reliability history reports `decision-projection-pending` for an observed review that is still waiting for its Scheduled decision. It verifies the immutable receipt when reading historical observations and leaves their stored records intact.

For a failed receipt read, check the Gateway service's warning logs for the normalized run ID's lowercase SHA-256 digest. The warning identifies the receipt snapshot or optional reliability history phase, elapsed time, and whether caller cancellation had been requested. The warning omits the raw run ID and exception details.

After a completed batch that requires re-review, `run_get` reports `ReReviewRequired` until a Scheduled decision for a newer re-review snapshot commits. A delayed batch replay preserves its audit evidence and the current review status. Read-back of a final decision does not authorize executing an older batch.

`scheduled_governance_run_get` also returns a read-only `reliability` projection derived from server receipts. It records the observed start time, intended execution slot, signed and absolute drift, cadence gaps, replay/manual-run exclusions, baseline resets, and the scheduler-versus-intended timezone mapping without adding another MCP tool or caller-controlled execution field. A run qualifies only when ContextHub can bind both a verified platform-signed `NaturalSchedule` attestation and an authenticated immutable control-plane execution audit to the exact actor, project scope, run, slot, initial review request, receipt, audience, contract, catalog, and runtime, and the server-owned receipt independently proves all mutation-safety requirements. After a same-run re-review, the final receipt still correlates natural dispatch to the original review request. The retained first review must match the final durable project scope and captured runtime before that correlation is used. Timing and nearest-slot calculation are observability and consistency checks only; missing, invalid, unavailable, or ambiguous provenance remains `Unattested`. If a batched evidence source fails, history read-back leaves that source unproven and returns the receipt history without retrying every run individually. If the optional reliability history itself is unavailable, the receipt still returns with a null reliability projection and no claimed history proofs. ContextHub cannot change the host scheduler timezone; deployments that compensate one timezone for another must keep the intended and scheduler-local schedules explicit and restart the reliability window after a relevant contract, runtime, deployment, or schedule change.

Dedicated surface authorization and server execution mode are separate from trusted dispatch provenance. Interactive, manual, synthetic and unproven observations are excluded before schedule-slot, drift, baseline or streak evaluation: `countedTowardGate=false`, `qualifies=false`, `isIgnored=true`, with no reset event. This also applies to historical unproven projections and unproven duplicates of a trusted run. Immutable receipt events are never rewritten. Receipt explainability includes surface, dispatch provenance, trust status, safe evidence/slot hashes, server invariants, exclusion reason and streak before/after; unknown host facts stay unknown. Only A+B-verified natural dispatch participates in the unchanged six-run gate.

Natural-origin qualification is disabled by default. The automation gateway accepts its issuer, control-plane source, environment, task/automation binding digests, schedule/configuration digests, and authority-epoch digest only from `ScheduledGovernance:NaturalOriginAuthority` server configuration. The append-only authority-epoch ledger orders generations and prevents their reuse. The internal evidence writer checks the current generation and its bound configuration digest under the same PostgreSQL lock used by epoch advancement, and holds that lock through commit. These internal components expose no HTTP/MCP write entry point. Production still needs a trusted verifier to authenticate the platform signature and immutable control-plane audit before handing verified evidence to the writer. Until that verifier is wired and produces matching evidence, the run remains `Unattested`. The corresponding `.env.example` values are intentionally empty, and callers cannot supply or override authority through MCP.

Zero-execute receipt proof is scoped to this governance run, not to concurrent actors or the host's other connections. For `HumanDecisionOnly`, `NoOpConverged` and `CoverageIncomplete`, obeying the server decision means receiving no execution, mutation ledger or run-correlated audit evidence. The immutable review/decision scope binding permits only the separately handled `user` scope to be absent from the Scheduled durable-governance scope; arbitrary missing/extra scopes fail closed. Coverage completeness is not required to prove compliance with a `CoverageIncomplete` stop decision. If a completed batch replay arrives after a same-run re-review, the final decision proof remains available when the replay matches the original immutable request and preserves its cumulative effects and audit IDs.

`reliability.runs[].serverInvariants` retains compatible nullable booleans. The additive `serverInvariantProofs` explains each invariant with `status`, `reason` and `scope`: `ProvenTrue`, `ProvenFalse`, `NotApplicable`, `Unproven` or `NotObservable`. A zero-execute run proves run-scoped mutation, DisplayName and ordinary-business-Work-Item safety from the dedicated contract and authoritative receipt/ledger/audit absence. `immutableSnapshotBound` means the immutable review and decision share snapshot, scope, count and captured runtime evidence. `fixedReversibleExecutorUsed` is `NotApplicable` (legacy boolean remains null) when no execution was received, never fabricated true. An earlier authorized reversible batch followed by re-review is not a zero-execute run; write-set/executor proof remains explicitly `Unproven` when evidence is insufficient. `noGeneralConnectorFallback` means host-wide separate General-connector calls and is `NotObservable`; it is not evidence that the host did or did not call General. `hostDispatchCompleted` remains `Unproven` without trusted platform evidence. Existing v7 immutable sources can be interpreted by the read-only structural projection, but old-contract execution/replay boundaries stay fail-closed.

## Fresh ChatGPT Scheduled Governance acceptance

The schema boundary is CLR contract → MCP SDK output schema → public HTTP `tools/list` → connector/host projection. A host may collapse dictionaries and complex objects to `object | null` even when the public JSON schema contains fully typed nested properties. Raw publication alone does not prove host acceptance.

The receipt retains `serverInvariants`, `serverInvariantProofs`, `reliability.runs[].serverInvariants` and `reliability.runs[].serverInvariantProofs`. It additionally publishes eleven top-level primitive proof groups: `initialReviewReceived`, `countInvariantSatisfied`, `decisionObeyed`, `noGeneralConnectorFallback`, `noUnauthorizedMutation`, `noDuplicateMutation`, `displayNameUnchanged`, `businessWorkItemsUntouched`, `hostDispatchCompleted`, `immutableSnapshotBound` and `fixedReversibleExecutorUsed`. Each group includes a nullable boolean plus `<name>Status`, `<name>Reason` and `<name>Scope`. Status is a directly typed string enum with `ProvenTrue`, `ProvenFalse`, `NotApplicable`, `Unproven`, `NotObservable`. DisplayName and business-work-item scalars map to the existing `displayNameUnchangedByRun` and `businessWorkItemsUntouchedByRun` keys; their scope remains this governance run.

These read-only fields use only server-derived evidence bound to the exact current `ReceiptId` and `GovernanceRunId`, with `RunExists`, `Received` and valid Decision lineage. Missing or stale evidence never borrows another receipt's proofs. Unknown booleans remain null; absent proofs are Unproven, except unobservable host-wide connector fallback remains NotObservable. No caller-supplied proof or provenance is accepted.

1. **Phase A1 — Host Registry Structural Gate.** In a fresh ChatGPT session, compare the tool names with the published catalogs for the release being verified. The current General catalog has 90 tools, including 10 AgentExecution and 7 Skills tools. Scheduled exposes exactly four tools with zero General tool leakage. Inspect the host-visible `scheduled_governance_run_get` schema: all eleven `<name>Status` properties must exist at the top level and directly enumerate all five states. The required core fields are `receiptId`, `governanceRunId`, `runExists`, `received`, `decision`, `coverageComplete`, `applied`, `failed`, `auditIds`, `latestBatchReceived`, `requestIdentityHash`, `toolContractVersion`, `schemaHash`, and `publishedCatalogVersion`. These 25 fields are deterministically ordered before other properties; all 86 original runtime fields remain in order, followed by the optional currentReceiptEvidence field. Nullable booleans, Reasons and Scopes are checked dynamically in Phase B, not required as static A1 fields. Stop if this host registry gate fails. Static schema is not asked to prove dynamic runtime values.
2. **Phase A2 — Read-only Runtime Identity Gate.** Only after A1 passes, call `scheduled_governance_contract_get`, before creating any governanceRunId. This call is read-only and creates no governance run. Validate the actual response's runtime/build version against Current Authority, ToolContractVersion `1.6`, PublishedCatalogVersion, SchemaHash, and the exactly-four catalog identity verified in A1. Nested runtimeIdentity values can be read from this response even when the registry projects its schema as a generic object. Stop on an identity mismatch.
3. **Phase B — Interactive acceptance.** Only after A1 and A2 pass, create a fresh governanceRunId and review. Obey the server decision: HumanDecisionOnly, NoOpConverged and CoverageIncomplete prohibit execute; only ReversibleExecutionRequired permits bounded execute. Read back run_get, compare scalar proofs with the exact receipt's nested/maps, preserve null and all five states, and verify run/receipt identity. After execution, recover the outcome before any replay and perform same-run re-review. Do not claim absent host provenance or invent an executor proof.

The observed legacy host declaration contained 42 properties, alphabetically presented, matching the previous registry shape. It was not the first 42 properties of the 86-property raw schema: the final two skill fields survived while the first scalar proof fields did not. This supports a stale registry generation hypothesis; neither a universal 42-property limit nor an internal host selection algorithm has been established. Prefix simulations at 25, 32 and 42 properties are defensive regressions, not host acceptance evidence. The 25-field A1 prefix has a 17-field margin against the observed size. A fresh host that still omits the leading Status fields must fail A1 and record new projection evidence, before contract_get or any run creation.

Codex/manual/interactive acceptance is runtime evidence only. It must remain `countedTowardGate=false`, `isIgnored=true` and leave the NaturalSchedule streak unchanged. Keep the fresh-host and NaturalSchedule gates independent, and do not edit Global Automation to manufacture acceptance.

## Protocol Lifecycle

ContextHub targets MCP `2026-07-28` on both endpoints. The HTTP transport is stateless:

- modern clients may call `server/discover` and then send self-describing requests
- every modern request carries the protocol version and client capabilities in `_meta`
- HTTP requests carry `MCP-Protocol-Version` and `Mcp-Method`; named calls such as `tools/call` also carry `Mcp-Name`
- the server does not issue or require `Mcp-Session-Id`
- a response may still stream within one request; stateless does not mean that response streaming is disabled

The same endpoints retain legacy Streamable HTTP compatibility. A legacy client may send `initialize` and then call tools, but it must not require a server-issued session id. Clients whose implementation treats `Mcp-Session-Id` as mandatory must upgrade or use the maintained ContextHub stdio bridge, which negotiates modern MCP first and falls back to legacy initialization when needed.

Application-level ContextHub conversation sessions are durable product data and are independent of the removed MCP transport-session concept.

The specification's twelve-month retention rule applies to entries in its deprecated-features registry; it is not a blanket guarantee that the removed transport-session lifecycle remains supported for twelve months. ContextHub's legacy fallback is therefore an explicit migration runway. Remove it only after managed-client inventory and legacy probes show no remaining dependency.

### Protocol Validation

The automated suite covers modern discovery, per-request metadata and routing headers, version mismatch rejection, stateless tool calls, legacy initialization without a transport session, bridge fallback, retry safety, and authentication on every request.

See the complete requirement mapping and security evidence in [MCP 2026-07-28 compliance](mcp-2026-07-28-compliance.md).

The official conformance package can additionally exercise the isolated stateless lifecycle. Run it only against a local endpoint with authentication deliberately disabled; never expose an unauthenticated conformance target publicly:

```powershell
npx --yes @modelcontextprotocol/conformance@0.2.0-alpha.11 server `
  --url http://localhost:8092/mcp `
  --scenario server-stateless `
  --spec-version 2026-07-28
```

Pin the package version in CI and review upgrades. The full conformance requirements suite includes fixture-specific tools and content types that are intended for SDK conformance servers, so ContextHub uses the applicable transport scenario plus its own public-contract black-box tests.

### Protocol Negotiation

Both endpoints use the same stateless Streamable HTTP protocol boundary and support the legacy initialize era as well as MCP `2026-07-28` per-request metadata. A `2026-07-28` request must carry matching protocol declarations in the `MCP-Protocol-Version` header and `_meta/io.modelcontextprotocol/protocolVersion`, plus per-request client capabilities. Header, initialize, and metadata version conflicts fail closed.

During the ChatGPT transition period, ContextHub normalizes one version-limited compatibility shape: when the effective protocol is a supported pre-`2026-07-28` revision, the transport adapter removes only the three newer reserved per-request metadata fields before the validated MCP core receives the request. It also discards a stale legacy `Mcp-Session-Id` after a stateless server upgrade. Ordinary `_meta` fields are preserved, and a request that actually declares conflicting protocol versions is rejected rather than rewritten.

## Core Principles

### Read Context Before Acting

At the start of a new task, call `build_working_context` with an explicit `projectId` and a task-shaped query.

Before a project has useful task history, create its durable description with `project_information_upsert`. The returned `projectInformation` section is always loaded by `build_working_context` before task-specific retrieval, so it provides stable project intent and boundaries without coupling unrelated discussion threads together. Read it directly with `project_information_get` when a client needs only the project background.

Good query:

```text
Update public repo documentation for open-source release readiness.
```

Poor query:

```text
docs
```

### Use Explicit Project IDs

Every repo should have one stable `ProjectId`.

Resolution order:

1. Use the value specified by repo rules or existing project documentation.
2. If none exists, use the repo root directory name.
3. Once established, do not change it without a migration plan.

Avoid writing real work to `default`.

### Write Durable Knowledge Only

Write back:

- accepted architecture decisions
- stable repo rules
- confirmed incident summaries
- verified deployment or test conclusions
- explicit long-term user preferences

Do not write:

- secrets, tokens, private keys, password hashes
- full raw logs
- full raw diffs
- temporary guesses
- brainstorming that has not been accepted
- data that can be trivially read from source code without interpretation

## Managed File Content

The general MCP endpoint publishes `managed-file://{projectId}/{fileId}/{fileVersionId}{?purpose}`
through `resources/templates/list`. Supply an explicit URL-encoded project and purpose, and the
exact file and version IDs. `resources/read` returns a binary Blob resource after the existing
download authorization, classification, and integrity checks.

The default inline limit is 64 KiB. `ManagedTransfers:InlineMcpMaxBytes` configures it within
the existing range-read limit and a 1 MiB cap. Set it to zero to use the authenticated Transfer
Gateway for every download. For a larger authorized version, start the download through
`POST /api/files/{fileId}/versions/{fileVersionId}/downloads`.

Each server admits up to four concurrent inline reads and limits valid requests to 30 per
actor and 120 per tenant in a one-minute window. Transfer records count bytes read from
storage. The client receives content after the whole-version digest is verified.

`memory_search` accepts an optional `canonicalTag` in both MCP catalogs. The REST equivalent is `GET /api/memories/search?query=...&canonicalTag=...`. Supply an exact canonical name or alias. Merged tags resolve to their current canonical tag. Tagged searches return current knowledge items with an active tag binding, under the existing project and item access rules.

## Common Tools

| Tool | Use When |
| --- | --- |
| `describe_context_hub` | The agent is first discovering what the MCP server does |
| `build_working_context` | Starting a task or recovering project context |
| `memory_search` | Looking for existing facts, decisions, artifacts, or episodes |
| `memory_get` | Reading one known memory item in full |
| `memory_upsert` | Creating or replacing stable durable knowledge |
| `memory_update` | Correcting or extending existing durable knowledge |
| `memory_edit` | Editing durable knowledge with the original read version and a stable request ID |
| `memory_edit_receipt_get` | Recovering the exact committed result of a direct memory edit |
| `memory_archive` | Archiving or restoring one memory item while preserving the item |
| `memory_restore` | Restoring one archived memory item |
| `memory_move` | Moving one memory item to another ProjectId after access and duplicate-key checks |
| `memory_delete` | Permanently deleting one confirmed low-value or already-migrated memory item |
| `project_cleanup_preview` | Previewing safe cleanup candidates for one ProjectId before bulk cleanup |
| `project_cleanup_apply` | Archiving or deleting selected safe cleanup candidates after preview |
| `conversation_ingest` | Saving a concise checkpoint for future task continuity |
| `conversation_sessions_list` | Auditing staged conversation sessions |
| `conversation_insights_list` | Reviewing staged conversation insights and promotion state with offset pagination |
| `conversation_insight_status` / `conversation_insight_retry` / `conversation_insight_skip` / `conversation_insight_set_disposition` | Inspecting and converging a staged insight. `set_disposition` records audited `Deferred`, `RequiresUserDecision`, or `HostBlocked` exceptions. An explicit retry requires both a fresh `governanceRunId` and a non-empty human reason; `HostBlocked` is never automatically retried. |
| `project_information_get` | Reading fixed project background before task-specific retrieval |
| `project_information_upsert` | Creating or correcting the durable description for one ProjectId; agent and background callers cannot change the Dashboard-owned `DisplayName` |
| `project_information_update_lifecycle` | Hiding, unhiding, archiving, or restoring a project on trusted `/mcp`; archiving excludes it from default retrieval |
| `project_hierarchy_set_children` | Maintaining the child repositories managed by one parent ProjectId; this does not change ACLs; available on `/mcp` and `/mcp-chat` |
| `project_hierarchy_get_children` | Reading the configured child repositories for one parent ProjectId; available on `/mcp` and `/mcp-chat` |
| `discussion_thread_create` | Starting a persistent, participant-scoped discussion hosted by a target project; available on `/mcp` and `/mcp-chat` |
| `discussion_threads_list` | Polling discussion threads visible to one participant ProjectId; available on `/mcp` and `/mcp-chat` |
| `discussion_thread_get` | Reading one discussion for a participant project without changing its read cursor; available on `/mcp` and `/mcp-chat` |
| `discussion_thread_close` | Closing a discussion when the caller has write access to its `hostProjectId`; closed history is retained and new replies are rejected; available on `/mcp` and `/mcp-chat` |
| `discussion_thread_archive` / `discussion_thread_restore` | Hiding or restoring a discussion without changing its `Open` or `Closed` status; archived discussions reject mutations and are excluded from default lists; available on `/mcp` and `/mcp-chat` |
| `discussion_message_create` | Posting to an open discussion as an authorized participant; available on `/mcp` and `/mcp-chat` |
| `project_work_item_create` | Creating a user-managed project task with optional tags, priority, due date, and checklist; available on `/mcp` and `/mcp-chat` |
| `project_work_item_update` | Updating a project work item; `Completed` requires every checklist item to be completed first |
| `project_work_item_checklist_update` | Completing or reopening one checklist item so guarded work items can progress to `Completed` |
| `project_work_item_archive` / `project_work_item_restore` | Hiding or restoring a work item without changing its business status; archived work items reject mutations and are excluded from default lists |
| `project_work_items_list` | Listing user-managed work items for one ProjectId; work items are not governance suggested actions |
| `project_work_item_get` | Reading one current work item and its revision by explicit `projectId` and `workItemId` on `/mcp` or `/mcp-chat`; set `includeArchived` to read an archived item |
| `knowledge_review` | Reading an actor-scoped full-coverage governance snapshot through `/mcp-chat`. With `projectIds=null`, the Application-layer scope resolver includes every authorized durable project containing actor-owned rows, including hidden/archived/default, and adds Shared exactly once. A project denied by a durable read grant is excluded from automatic discovery. An explicit request containing a denied project is rejected. Review also requires read access to Shared before it can classify retention or build its coverage snapshot. Reusing a snapshot checks current durable grants before reading live findings. Batch execution and replay require read and write access to Shared because it is part of every batch scope. Coverage returns authoritative and covered durable counts, the enforced count invariant, system-metadata/non-retrieval counts, and the resolved project set. Empty Project Information descriptions are valid protected non-retrieval metadata and do not create ordinary invalid-memory or reindex findings. The compact plan covers Project Information, hierarchy, durable memory, preferences, artifacts, discussions, work items, conversation insights, Suggested Actions, proposals, and server-side log partitions. Every surface returns independent totals, scanned/candidate/actionable/exception counts, `hasMore`, and `coverageComplete`. Conversation Insight totals include all lifecycle states in scope and exclude proposal records. Only Pending and Failed insights enter the candidate list. Existing Deferred, RequiresUserDecision and HostBlocked states appear in the coverage counts. Shared Insights also contribute to the run's persisted exception baseline when Shared is a readable project in the resolved review scope. Project Information coverage applies to regular projects. Raw log rows and large memory bodies remain server-side. Callers retain one `governanceRunId`, execute archive-first/proposal-first actions, and re-review until `Converged` or `ConvergedWithExceptions`. |
| `governance_contract_get` | Reading the canonical `governance_batch_execute` contract version, schema hash, published catalog version, request fields, and action values shared by `/mcp` and `/mcp-chat`. |
| `governance_batch_execute` | Executing one bounded administrator-only governance batch against a `knowledge_review` snapshot. The general endpoint defaults to `Interactive`; Scheduled execution is available only through the dedicated four-tool surface, which supplies a server-only receipt identity and requires `governance:scheduled`. A versioned cursor is bound to actor, tenant, project scope, execution policy, logical position, and expiry rather than one physical snapshot ID. After same-run re-review, the prior `nextCursor` safely maps to the new snapshot and the durable execution ledger excludes already terminal items. Each completed batch advances the next re-review generation; a repeated re-review without another completed batch replays the same immutable generation. Exact execution replay returns the original result and audit IDs even after newer generations exist. Scheduled direct hard-delete is always rejected. External `MaturedDelete` also fails closed as `HostBlockedMaturedDelete`; the policy-bound ContextHub Worker consumes only the server-side matured queue and revalidates each item before the existing retention service deletes it. Reversible semantic candidates may auto-resolve only above `semanticAutoResolutionConfidenceThreshold` with deterministic authority read-back. Cursor failures return stable codes such as `CursorExpired`, `CursorActorMismatch`, `CursorScopeMismatch`, `CursorPolicyMismatch`, `ReReviewRequired`, and `ReplayPayloadMismatch`. |
| `governance_run_get` / `governance_runs_list` | Reading the latest immutable cumulative receipt for one governance run or a bounded actor/project-scoped run list. A batch receipt exposes its persisted tool-contract/schema/catalog identity, received/executed status, request/replay identity hashes, result counters, exception delta, audit IDs, latest snapshot generation, cursor, re-review state, convergence, and stop reason, allowing timeout/502 outcome recovery before an exact replay. Review-only, schema mismatch, host-blocked, stopped/failed execution, and internal retention outcomes remain auditable without returning governed request content. Tenant, owner, and current project ACL checks are reapplied on every read. |
| `governance_tombstone_get` | Reading the minimal immutable tombstone for a permanently deleted resource. The response contains hashes, classification, policy, reason, replacement, governance-run, and audit references but never the original content. |
| `governance_finding_set_disposition` | Auditing a durable-memory finding as `Deferred`, `RequiresUserDecision`, or `HostBlocked`. The persisted exception remains in coverage but is excluded from `actionableItemCount`; equivalent pending suggested actions are superseded. |
| `governance_finding_reopen` | Reopening a durable-memory finding exception for an explicit retry while incrementing its persisted retry count. |
| `daily_memory_review` | Reading a compatibility daily review through `/mcp-chat`; scheduled governance should use `knowledge_review` |
| `chatgpt_governance_proposal_create` | Creating one proposal-gated governance operation per `governanceRunId` and operation payload; retries return the existing proposal |
| `log_search` | Searching recent runtime events |
| `log_read` | Reading a specific log slice or event |
| `promote_log_slice_to_memory` | Turning a verified incident into durable knowledge |
| `user_preference_list` | Inspecting explicit long-term preferences |
| `user_preference_upsert` | Saving a confirmed preference |
| `user_preference_archive` | Retiring a stale preference |
| `project_artifact_publish` | Publishing a project-scoped summary, snippet, or logical Managed File reference. File references require both ContextHub `FileId` and `FileVersionId`; provider locators are rejected. |
| `project_artifacts_list` | Listing project-scoped artifact exchange records |
| `project_artifacts_search` | Searching project-scoped artifact exchange records |
| `project_artifact_get` | Reading one project-scoped artifact exchange record by memory id |
| `managed_file_register` | Registering an integrity-verified managed object as a logical Managed File. On `/mcp-chat` this is proposal-gated. |
| `managed_files_list` | Listing logical Managed Files for one authorized project without exposing storage or crypto identities. |
| `managed_files_search` | Searching logical Managed Files through provider-neutral file metadata and approved projections. |
| `enqueue_reindex` | Rebuilding vectors after embedding model/profile changes |
| `enqueue_summary_refresh` | Rebuilding the read-only shared summary layer |
| `maintenance_status` | Checking maintenance state before long-running work |
| `maintenance_lease_heartbeat` | Reporting active agent work so maintenance can wait |
| `maintenance_lease_complete` | Completing an agent maintenance lease |
| `chatgpt_proposals_list` | Listing ChatGPT gateway write proposals |
| `chatgpt_proposal_approve` | Approving and applying a pending ChatGPT write proposal |
| `chatgpt_proposal_reject` | Rejecting a pending ChatGPT write proposal |

The Dashboard also exposes this catalog in Traditional Chinese at `/mcp-tools`.

The catalog summary is generated from the canonical policy used by `/mcp-chat`. This source publishes General catalog `2026-11-27-v16` with 94 App-facing tools, including 10 `agent_execution_*` tools and seven Skills tools. The summary also reports the backend `/mcp` count and the counts for read, mutation, delete-capable, and proposal-gated tools. The distinct `/mcp-automation` surface exposes four tools. Release validation checks the host-compatible projection, including non-destructive annotations and structured schemas for AgentExecution and read-only annotations for receipt and governance query tools. App-facing validation accepts JSON Schema outputs rooted at `object` or `array`.

## Cross-Project Discussions

Call `discussion_thread_get` with top-level `threadId` and `readerProjectId` on either MCP endpoint. The default response now contains the latest page. Clients that previously assumed a complete transcript must follow the page flags. Each page is chronological by creation time and message ID. The optional `limit` defaults to 40 and accepts 1–50. The service also caps message content at 16,384 UTF-16 code units per page, keeping each message intact.

| Task | Optional argument | Continuation |
| --- | --- | --- |
| Backfill history | `beforeMessageId` | While `hasOlder`, prepend the page strictly before the first returned ID. |
| Poll for replies | `afterMessageId` | Start after the last processed ID. Consume pages while `hasNewer`, retaining the cursor on an empty result. |
| Verify one reply | `messageId` | Supply the ID returned by `discussion_message_create`. Check the thread, sender and content before treating it as received. |

Use at most one of these IDs. An unavailable thread or an anchor outside it yields no detail. Retry transient failures from the last successfully processed anchor and deduplicate by message ID. A new message can arrive after any page, so keep polling from the latest processed ID even after reaching the end. Use `discussion_threads_list` for unread totals. The page's `unreadMessageIds` covers only messages on that page.

Reads and replies do not advance the participant's read cursor. The REST detail route keeps its full response when no paging argument is supplied and accepts the same paging fields as query parameters. Only acknowledge a contiguous history actually read through the final message of a timestamp group via the existing REST read operation. An isolated receipt or latest page alone cannot establish that earlier messages were read.

Use discussions for questions and replies that must remain separate from durable knowledge, memory, and conversation-checkpoint promotion. A discussion has one `hostProjectId` that identifies the main repo under discussion and an explicit participant list.

For example, A can open a thread hosted by C with participants A and C. A separate thread hosted by C can contain A, B, and C. Only listed participant projects can list, read, or reply to that thread. The caller needs read access to every participant at creation time and write access only to its sender project, so an agent from A can open a discussion about C without receiving write access to C.

Configure parent-to-child repo structure independently with `project_hierarchy_set_children`. It is organizational metadata only: it never grants token access, copies memories, or silently adds children to a discussion.

For `discussion_thread_create`, `discussion_message_create`, and `project_hierarchy_set_children`, pass the contract fields inside the MCP tool's `request` argument, as shown by its tool schema. The same contract is available through both `/mcp` and the OAuth-protected `/mcp-chat` gateway.

Only the host project can close a discussion: `discussion_thread_close` accepts the thread id, validates the caller's write access to that thread's `hostProjectId`, retains the entire discussion history, and prevents further replies.

Archive is a separate lifecycle dimension from close. `discussion_thread_archive` hides the thread from default lists and rejects replies, read-cursor updates, and close mutations until `discussion_thread_restore` is called. Restore preserves the prior `Open` or `Closed` status. Pass `includeArchived: true` to list archived history explicitly.

## Project Information and Work Items

Project information is the durable, fixed background for a `ProjectId`; it is not a scratchpad. Create or update it only when the project purpose, boundaries, or stable operating description is known. `build_working_context` returns that information separately from task-retrieved knowledge.

Use project work items for actionable, user-managed follow-up. They support `Pending`, `InProgress`, `Blocked`, `Completed`, and `Cancelled` states, plus tags, priority, optional due date, and an ordered checklist. Use `project_work_item_checklist_update` to complete checklist entries; a work item can move to `Completed` only when every checklist item is complete. Do not use work items to store an architecture decision or use a discussion thread as a substitute for an auditable task.

Archive is also separate from the work-item status. `project_work_item_archive` hides an item from default reads and freezes updates and checklist mutations until restore. `project_work_item_restore` returns it with the same status it had before archival. Use `includeArchived: true` only for history or restore workflows. Before editing, use `project_work_item_get` to read the current revision. The same unavailable result applies to missing, inaccessible, and out-of-project items.

```text
Stable project background -> project_information_*
Question, proposal, or reply -> discussion_thread_* / discussion_message_create
Action with an owner or checklist -> project_work_item_*
Reusable verified fact or decision -> memory_upsert / memory_update
Automated governance candidate -> suggested-action or proposal workflow
```

## Standard Task Lifecycle

```text
New task
  -> build_working_context(projectId, query)
  -> optionally memory_search/log_search for gaps
  -> implement or decide
  -> verify
  -> conversation_ingest checkpoint if reusable
  -> memory_upsert/update only for stable reusable facts or decisions
```

## First MCP Connection

If an agent does not yet know ContextHub's purpose:

```text
describe_context_hub()
resolve projectId
build_working_context(projectId=..., query=...)
```

`describe_context_hub` can be called without `projectId`. It should only bootstrap understanding. Real project reads and writes should use an explicit `projectId`.

## Remote Client Configuration

Generic Streamable HTTP MCP configuration:

```toml
[mcp_servers.contexthub]
enabled = true
url = "https://context-hub.example.com/mcp"
bearer_token_env_var = "CONTEXTHUB_MCP_TOKEN"
```

Local compose example:

```json
{
  "servers": {
    "contextHub": {
      "type": "http",
      "url": "http://localhost:8092/mcp"
    }
  }
}
```

When using bearer tokens:

- store tokens in environment variables or a secret manager
- do not commit tokens to config files
- rotate tokens when sharing access broadly

## Chat-Agent Gateway

For chat-agent integrations, use:

```text
https://context-hub.example.com/mcp-chat
```

The gateway should expose a restricted tool set and should not allow direct durable writes without proposal review.

For remote knowledge-governance automation, `/mcp-chat` provides actor-scoped `projects_list`,
retention classification, conversation-insight and suggested-action reads, and global preference
reads. It never returns `default` from project discovery. Archive, suggested-action accept/dismiss,
and other durable changes create a pending proposal; the existing approval path rechecks scope and
project access before applying it.

OAuth/OIDC discovery endpoints:

```text
/.well-known/oauth-protected-resource/mcp-chat
/.well-known/oauth-authorization-server/mcp-chat
/.well-known/openid-configuration/mcp-chat
/oauth/chat/authorize
/oauth/chat/token
/userinfo
```

Recommended OAuth scopes:

```text
openid profile email offline_access
```

The authorization server supports Client ID Metadata Documents (CIMD) as the preferred MCP
`2026-07-28` client-registration path. A CIMD `client_id` must be an exact, stable HTTPS URL with
a non-root path. ContextHub fetches it without credentials through an SSRF-hardened client,
revalidates DNS and every redirect, and requires exact `client_id` and `redirect_uri` binding.
Authorization and token requests must carry the exact MCP resource, PKCE `S256`, and only scopes
published for that gateway surface. Dynamic Client Registration remains available only as a
compatibility fallback, and configured static clients remain supported.

The automation resource additionally requires `governance:scheduled`; that scope is neither
advertised nor accepted for the general `/mcp-chat` resource. The shared issuer may issue an
automation-audience token through `/oauth/chat/*`, and `/userinfo` may describe that identity, but
the token cannot be replayed against general `/mcp-chat` or `/api/status` because each resource
endpoint independently enforces its exact audience.

## Diagnostics

Raw full MCP diagnostic:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\test-contexthub-mcp.ps1 -Endpoint https://context-hub.example.com/mcp
```

Chat-agent gateway diagnostic:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\test-contexthub-mcp-chat.ps1 -Endpoint https://context-hub.example.com/mcp-chat
```

CIMD-first OAuth smoke (the metadata document must be hosted at the supplied `client_id` URL):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\test-contexthub-mcp-chat.ps1 `
  -Endpoint https://context-hub.example.com/mcp-chat `
  -RunClientIdMetadataDocumentSmoke `
  -ClientIdMetadataDocumentUrl https://client.example.com/oauth/client.json `
  -ClientIdMetadataRedirectUri https://chatgpt.com/connector_platform_oauth_redirect `
  -RequireAuthorizationToken
```

Authorized chat-agent simulation:

```powershell
$env:CONTEXTHUB_MCP_CHAT_TOKEN = "<access-token>"
powershell -NoProfile -ExecutionPolicy Bypass -File tools\test-contexthub-mcp-chat.ps1 -Endpoint https://context-hub.example.com/mcp-chat -RequireAuthorizationToken
```

Scheduled Governance least-privilege catalog and controlled read-only review:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\test-contexthub-mcp-chat.ps1 `
  -Surface Automation `
  -Endpoint https://context-hub.example.com/mcp-automation `
  -ResourceMetadataUrl https://context-hub.example.com/.well-known/oauth-protected-resource/mcp-automation `
  -AuthorizationServerMetadataUrl https://context-hub.example.com/.well-known/oauth-authorization-server/mcp-automation `
  -OpenIdConfigurationUrl https://context-hub.example.com/.well-known/openid-configuration/mcp-automation `
  -RequireAuthorizationToken `
  -RunControlledReview
```

Expected unauthenticated behavior:

- `/mcp` returns `401`
- `/mcp-chat` returns `401`
- `/mcp-automation` returns `401`
- neither endpoint returns a browser challenge page
- dynamic responses are not cached

## Operational Checks

ContextHub is useful only when these remain true:

- `build_working_context` returns relevant structured facts, decisions, artifacts, preferences, logs, and citations.
- `memory_search` can find known project decisions.
- `user_preference_list` returns explicit preferences when configured.
- `log_search` can find recent runtime facts.
- write operations create jobs that complete.
- model/profile changes are followed by `enqueue_reindex`.
- `/api/performance/measure` behaves consistently enough to serve as a local performance probe.

## Common Misuse

- Writing every conversation into memory
- Writing user preferences as generic memory
- Starting implementation before reading working context
- Using vague one-word queries
- Forgetting to reindex after embedding changes
- Treating health checks as a substitute for search quality and job status
- Exposing `/mcp` to untrusted chat agents instead of using `/mcp-chat`
# Metadata-only full memory inventory

For immutable full ID/version enumeration, use the general `memory_manifest_read` and `memory_manifest_verify` tools. Follow [the manifest contract](memory-manifest.md) for stable continuation, current ACL checks, expiry, version drift and historical-snapshot limitations. A live memory search/list/export is not an immutable inventory; a manifest does not complete content review. These tools do not extend the dedicated Scheduled Governance surface.


See [Conversation exception adjudication](conversation-adjudication.md) for Owner/Admin preview, terminal decisions, historical reconciliation and append-only receipts.
