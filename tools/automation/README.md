# Scheduled Governance Automation Readiness

## Contract 1.6

The four names and the execute schema are unchanged. Catalog v12 pins the new
four-tool schema digest. The optional receipt argument `currentReceiptProofOnly`
defaults to false. Never combine it with disabled history. Only use this
projection after discovering the v12 option and checking the contract. Keep
intermediate recovery on `includeReliabilityHistory: false` and final acceptance
on complete history. Match the receipt GUID and the exact run ID in
`reliability.runs`, then compare all eleven proofs. A single observation
cannot establish a gate or a streak.

Retain the complete previous v11 release with its own validator, automation
artifact, and host registration. Resolve pending batches under their original
identity before cutover. Never replay a request across versions or reinterpret
an old receipt as current. Restore the matching application, routing, host and
client identities together on rollback. Check discovery and runtime identity
again before resuming dispatch. No rollback can undo data writes.


`scheduled-governance-automation.json` is the offline canonical contract for the ContextHub scheduled Automation migration. It is a reviewable artifact, not a live ChatGPT Automation export and it must not be copied into or edited through the production UI by a script.

Validate the artifact without network access:

```powershell
pwsh -NoProfile -File tools/automation/validate-scheduled-governance-automation.ps1
pwsh -NoProfile -File tools/automation/test-scheduled-governance-automation-validator.ps1
```

The validator enforces the exact four-tool catalog, the published aggregate input/output schema identity, `governance:scheduled` scope, `/mcp-automation` resource, four-hour cadence, six-run reliability window, fresh run identifiers, server-only scope resolution, all four server decisions, fixed reversible bounds, isolated-only synthetic fixtures, compact evidence, and forbidden fallback or authority controls. Custom spec paths are checked against the catalog version and digest in the checked-in artifact. Gateway contract tests separately compare that artifact with the server schema. The initialize server version represents the catalog identity.

For intermediate receipt recovery, send the same run ID with `includeReliabilityHistory: false`. If the receipt is unavailable or cannot establish the original batch outcome, stop and report an unknown outcome without resubmitting. Full history is requested for final reliability qualification. The offline self-test rejects catalog/schema drift, a lost or disabled receipt recovery option, general-tool fallback, `/mcp-chat`, reused run identifiers, client-selected projects, Production synthetic fixtures, and irreversible policy changes.

After the Automation OAuth gate is available, run the black-box verifier. Without a token it performs only protected-resource discovery and offline contract readiness; it never attempts a different surface or an alternate transport.

```powershell
pwsh -NoProfile -File tools/test-contexthub-scheduled-governance-acceptance.ps1 `
  -Mode A0 `
  -Endpoint https://context-hub.example.com/mcp-automation `
  -OAuthResource https://context-hub.example.com/mcp-automation `
  -RequireAuthorizationToken
```

To inspect an existing run without starting a review, use `-Mode Receipt -GovernanceRunId <exact-run-id>` with the same dedicated OAuth endpoint and resource. Add `-ExpectedReceiptId <receipt-guid>` when an existing audit record identifies the specific receipt. This mode requires a token. After validating the endpoint, catalog and contract, it calls the contract and receipt tools. It requests reliability history and reports the counters the server supplied. Per-run provenance comes from the exact matching receipt. An observed receipt exits 0. A missing receipt, different receipt ID or rejected lineage exits 2. A transport or contract error exits 1. This mode leaves A0 and A1 acceptance unset.

The receipt output distinguishes an unavailable history, an absent match, and an ambiguous match from a unique receipt. For a unique match, it reports dispatch evidence, qualification and streak. The `proofCorrelation` field compares the 11 invariants across the top-level receipt, its proof maps and the matching history entry. Each invariant is reported as `Consistent`, `Missing` or `Mismatch`. A run qualifies in this report when all 11 comparisons are consistent, Host completion is proven and the matching entry reports signed, trusted natural-origin evidence and qualification. A trusted run can also enter reliability evaluation and reset the streak. An exit code of 0 confirms receipt readback only.

`-Mode A1 -A1Environment Production` consumes only a server-reported naturally available reversible candidate. The runner never creates fixtures. Synthetic fixtures require an externally provisioned isolated endpoint and explicit `-AllowIsolatedSyntheticFixtures`; that switch is rejected for Production.

For A1, provide `-A1CheckpointPath` in an existing directory, or provide `-EvidencePath` to use its `.a1-checkpoint.json` sibling. Use one checkpoint path per acceptance attempt and retain it with the evidence. The runner claims that path before the first review and saves the run ID and a digest of the endpoint, OAuth resource, environment and contract. A later invocation with the same checkpoint reads only that run's receipt and writes the result to stdout with a non-acceptance exit code. Use a new checkpoint only when starting a separately authorized attempt. This file coordinates runners sharing the same path on one filesystem.

The runner uses only the four published tools. It checks initialize identity, catalog and schema, invokes forbidden tool names only to confirm rejection, and records compact JSON evidence. A0 never calls the executor. A1 starts from a fresh review receipt with no earlier batch. It reads the completed batch receipt before replay and checks the approved snapshot, contract, execution totals, and audit IDs. An unavailable or mismatched receipt stops the verifier before replay. After sending the original request again, the verifier checks the replay response and reads back the durable counts, request identity, and audit IDs before same-run re-review. After a lost response, it reads the same-run receipt once and records uncertainty without calling the executor again. Protected `DisplayName` and business Work Item evidence requires an independent read-only observation before and after the run. To coordinate the after observation, supply `-ProtectedInvariantReadbackRequestPath` and `-ProtectedInvariantEvidencePath` with separate, fresh paths. The verifier writes the request atomically after validating the final review receipt, then waits up to `-ProtectedInvariantReadbackTimeoutSec` (30 seconds by default). The observer reads the request, collects after values for the same scope as before, and atomically publishes the manifest at the evidence path. The request contains only the binding shown below. Copy it unchanged. Keep the path for the verifier's own `-EvidencePath` distinct from both files.

The manifest must match the exact run, validated OAuth resource, and initial and final review receipt IDs. A missing or unmatched manifest leaves acceptance incomplete. The binding correlates observations with a run. The observer remains responsible for collecting the values from the authorized scope.

A complete review must prove that the authorized, covered, scanned and total memory counts agree, with Shared counted once and user scope handled separately. The initial receipt and the A0 final receipt must each confirm no batch, zero execution totals and an empty audit ID array. For A1 the final receipt must confirm the re-review decision and preserve the request identity, audit IDs and cumulative counts verified after replay. The verifier requests the protected manifest after those checks pass.

An A1 final review can stop at `HumanDecisionOnly`. An available exception delta must report a new or escalated exception. With no delta, the review must report a human-decision candidate or governed exception. The verifier records these counts and makes no additional executor call after that decision.

An initial execution or exact replay timeout, JSON-RPC error, tool error or response that cannot prove the expected run and snapshot triggers one receipt lookup for the same run with history disabled. The lookup must match the verified contract and identify whether the run exists. The verifier records the observation and stops without sending another execution or claiming replay acceptance.

```json
{
  "binding": {
    "governanceRunId": "scheduled-acceptance-example",
    "resource": "https://context-hub.example.com/mcp-automation",
    "initialReceiptId": "84758af4-6c9c-4e82-80bd-8a7b68858727",
    "finalReceiptId": "2a4335df-a9ca-456c-9091-17a928ad87ba"
  },
  "displayName": { "before": "ContextHub", "after": "ContextHub" },
  "businessWorkItems": [
    {
      "id": "6d2aecbd-09eb-4a8a-ae32-55f23c349299",
      "before": { "status": "InProgress", "isArchived": false },
      "after": { "status": "InProgress", "isArchived": false }
    }
  ]
}
```

Use distinct Work Item IDs and record a valid status and JSON boolean before and after each item. Supply an empty array only when the independent readback found no business Work Items in scope.

The runner does not call REST, database, admin, general MCP, or fallback surfaces, and it does not modify the live Automation configuration. Omit `-EvidencePath` to keep evidence on stdout; when used, it writes one compact JSON record to the caller-selected path.

## Verify the live schedule owner

Use the scheduler's own inventory to identify the existing automation, its owner, enabled state, effective schedule and timezone, configured resource, and most recent dispatch. Check all scheduler scopes authorized for the deployment for other enabled entries targeting the same governance scope. Record which scopes were checked. If the inventory is unavailable or incomplete, report the owner or singleton status as unknown.

For each accepted natural slot, correlate the immutable scheduler dispatch record and signed slot identity with the initial review and exact ContextHub receipt. Verify that at most one owner dispatched that slot and account for any overlapping, manual or duplicate runs. The server's tenant/owner/run lock serializes requests for one run. The A1 checkpoint file also coordinates local attempts sharing one path. Cross-run, cross-host singleton acceptance needs scheduler evidence covering separate run IDs.
