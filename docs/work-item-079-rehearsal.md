# Work Item definition migration rehearsal

This candidate compares two release records and a database observation offline.
It has no production entry point. A match always returns `Deployable = false`.
It cannot grant permission, install a migration, issue a receipt or start a writer.

## Why the retained reader matters

The older five-state reader cannot materialize the stored sixth state. First
prepare a six-state reader that preserves the original five-state semantics and
can replay historical receipts. Verify the reader against the same isolated
database used for the writer rehearsal. Before any production release,
the existing release process must still verify reader compatibility with
the target database under its original guards. Keep the complete, verified
reader release available for any authorized rollback.

The rehearsal pins the reader from PR #384 at
`d80a99d18b332632289f51cab8bc7b35d48ae901` (tree
`f5c33577574de1099427ad89268c816110a3fbf7`). Preserve that commit in the
integration branch's ancestry so a full clone can still retrieve it after
the review branch is removed. The reader deliberately limits new writes to
the original five values. Keep those restrictions confined to the retained
reader. The integrated writer must continue to support all six values,
including `InDevelopment`. Git ancestry alone grants no release authority.

The change adds only `079_project_work_item_in_development.sql`. The existing
`079_activity_projection_schedule.sql` stays in both inventories. Compare
full filenames in byte order, without reducing names to numeric prefixes.
The schema changes from 82 entries to 83. A successful migration remains
committed when the application rolls back.

## Candidate contract

The independent plan pins the reader and writer source commits, authority,
two consecutive promotion revisions, versions, target and rollback contract.
The test constructs synthetic commits using temporary Git objects without
updating any references. A real approval must come from outside this model.
Both captured release records use the new target revision. The previous
promotion is identified by its own commit and its recorded source and version.

| Checkpoint | Required database observation |
| --- | --- |
| BeforeMigration, VerifyUnapplied | Exact old ledger and validated old constraint, no committed transition |
| BeforeStage, BeforeApply, VerifyWriter | Exact new ledger and validated new constraint, committed transition |
| ValidateRecovery, PrepareRollback, VerifyReader, RetainedRestart | Same committed transition and new ledger, even when running the reader |

Finish and confirm the database transaction before staging the writer.
Staging recovery can clear a pending record without calling rollback preparation.
Check the committed state in recovery admission as well as before applying
and verifying the retained reader. The stage names describe candidate checks,
not changes to the controller journal.

On an unknown commit outcome, keep writers drained and the guard active.
Require reconciliation against the authoritative database and an independent
durable outcome for the same release pair. Never infer the schema from a
baseline flag, binary version or the number of rows alone. Do not rerun the
migration on ambiguous acknowledgement, delete history or reduce the constraint.

## Run offline

Use PowerShell 7.4 or later from a complete checkout with the two review
commits available locally. The fixture needs Git with `merge-tree --write-tree`.

```powershell
./tools/deployment/tests/Test-WorkItem079Rehearsal.ps1
```

The harness checks the exact source and migration trees. It exercises wrong
lineage, wrong SQL content, request binding, interrupted outcomes, invalid
ledgers and missing prerequisites. Optional `-FixtureDirectory` consumes the
eight named snapshots defined in the test. This mode does not contact a database.

The flags in these tests model independent checks. They cannot establish
that a production lock is held, writers have drained, the database and images
match, or an authorization is fresh. A production adapter would have to obtain
those facts from the protected controller under its existing lock, verify an
independent durable outcome across restart, and retain all prior admission
and rollback checks. This rehearsal does not change the existing same-schema
or 057-to-058 paths.

## Optional lost-reply experiment

From the repository root, use PowerShell 7.4+, Node.js 22+ and a disposable
Docker daemon with the pinned PG17 image already cached.

```powershell
pwsh -NoProfile -File tools/deployment/tests/Test-WorkItem079Rehearsal.ps1 -ReceiptLab
```

This separate test starts two network-disabled clusters with synthetic data.
It checks the same Git pair and promotion lineage, consumes one external intent,
then commits the exact 079 SQL, ledger entry and unique marker together.
It discards client stdout and ends the backend session after commit. This
simulates loss at the application boundary without claiming a network fault.
After killing and restarting both clusters, fresh connections check the
cluster IDs, transaction ID, binding, ordered ledger and validated constraint.
Only a current, spent intent can record a reconstructed observation. Losing
that response too must still permit readback without a second write.

Both clusters are under the same test operator. The harness retains the
original binding in memory across database restarts. It does not implement
a protected provider, host recovery, authorization, writer drain, atomic
cross-database commit or protection against restoring both snapshots.
A recovered observation cannot authorize a retry or admission. In production
an independent owner must protect the intent and high-water record from
being rolled back with deployment state. The controller must recheck its
existing guards before any action. No enrollment ticket grants migration
authority.

## Recovery admission boundary

`tools/deployment/tests/WorkItem079.RecoveryBoundary.ps1` supplies a
**negative-only** callback for an isolated controller transaction test.
It requires the controller's ledger check and the separately pinned
enrollment response parser. The caller must provide isolated journal
storage and use a disposable release mutex. Never attach this callback
to a live journal. Rejection inside recovery latches the pending entry
as rollback failed. An unavailable provider must normally be detected
before entering a real transaction.

The test passes a journal, an archived plan, a separate enrollment
context and a synthetic reply reader. It checks that even a confirmed
Complete receipt with a matching ledger cannot authorize recovery.
A callback that simply returns a negative boolean would return normally
and permit the transaction to proceed. The rejection must throw.

The receipt experiment removes temporary Git objects. Its log retains
the synthetic IDs for correlation only. Future recovery needs independently
retained commits, promotion objects and a protected record binding the
specific migration, target, transaction, database, ledger, expiry and
provider generation. A tree ID cannot replace a missing commit. The
enrollment parser authenticates neither the input channel nor this
migration. No production adapter or new authority is installed.

## Before opening a transaction

Run `tools/deployment/tests/Test-WorkItem079Preflight.ps1` only in a clean
Windows PowerShell 7.4+ process with the independently verified release
lock and transaction functions already loaded. Supply the original receipt
experiment log as `-ReceiptLog` and its separately archived SHA-256 digest
as `-ReceiptSha256`. The test generates a disposable mutex and journal.
It does not load a production controller, accept a deployment destination,
or perform a real build, stage, database write or release.

Check the historical fixture under the release mutex, before invoking
the transaction function. Missing, stale or mismatched observations must
leave both existing journal bytes and the absence of a lock file intact.
The positive control runs the transaction state machine with synthetic
callbacks only. A separate seeded settled revision must be a no-op.
This tests ordering, not authorization. The test synthesizes replies from
the archive. Its epoch and revision come from the earlier lab contract.
It cannot independently attest freshness, identity or a current watermark.

A production integration needs a separate protected migration decision,
a verified rollback package, independent replay protection and fresh
writer and drain checks under the same lock. It must keep
existing managed-writer and schema checks. A historical receipt cannot
supply those checks.

## Candidate receipt protocol and cutover

The [offline codec](../tools/deployment/tests/WorkItem079.ReceiptContract.ps1)
implements only a proposed version 2 readback. Run the
[fixed vectors](../tools/deployment/tests/Test-WorkItem079ReceiptContract.ps1)
with PowerShell 7.4 or later. Neither script loads a provider.
The existing enrollment v1 protocol and its four operations stay unchanged.
Never translate a v1 ticket, prefix, Complete response or admission into a
migration decision. Do not negotiate down on error.

Use exactly one compact UTF-8 JSON object, no BOM, trailing newline, duplicate
properties or additional bytes. The fixed vector defines the property order.
Use lowercase D-format nonzero GUIDs, positive signed 64-bit decimal integers
without rounding, and uppercase SHA-256 hex. The query fixes version 2,
action Receipt and operation WorkItem079. A reply echoes the entire query
and appends status as the last property. Observed requires exit 0 and
Unproven requires exit 1. Both are historical observations only. The caller
must never branch on the truthiness of the returned object. Missing replies,
partial frames, timeouts and mismatches leave the release closed.

### Required handoff before integration

1. The release owner retains the exact commit and promotion objects, both
   image digests and the recovery package. Freeze the manifest as an immutable
   byte artifact. Bind the host, tenant, actor, target, database identity,
   transaction, reader and writer identities, two ledger inventories, SQL
   blob, validated constraint, allowed purpose and expiry. Include controller,
   lock, client, provider and rollback pins. Hash the exact bytes without
   reserializing. A test log digest is never an authority manifest.
2. The independent provider owner supplies the protected manifest digest,
   provider, window, epoch and expected spent revision via a trusted path.
   Use a new request ID for each read and preserve the original transaction ID.
   An isolated versioned provider must compare these fields to its current
   durable record, verify revocation, expiry and the external watermark,
   and check the committed database marker before reporting Observed.
   The query cannot mint, advance or consume a grant. A separate protected
   decision is required for every authorized mutation.
3. Verify that the independent high-water record survives any supported
   restore of deployment or authority state. After a restore, keep admission
   closed until the current generation and re-enrollment are proven.
   This rehearsal requires no new backup system or backup inventory.
4. Only after independent review, test the pinned new endpoint in isolation.
   Require authenticated transport, one bounded frame (4096 bytes), EOF,
   empty stderr and verified process completion. Compare both versions before
   enabling any integration. Recheck evidence, drain and original guards under
   the release mutex before opening a transaction.
5. On mismatch, disable the candidate route and preserve both journals.
   Resolve uncertain writes by readback only. Keep the existing v1 enrollment
   service for its original duties. If 079 committed, retain the 83-row
   inventory and use the six-state reader for authorized rollback. Never
   replay the migration or restore an older authority snapshot to reopen.

The codec authenticates no sender. It does not implement a provider, a
migration grant, a version switch or a deployment entry point.
