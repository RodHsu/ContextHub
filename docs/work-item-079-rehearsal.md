# Work Item definition migration rehearsal

This candidate compares two release records and a database observation offline.
It has no production entry point. A match always returns `Deployable = false`.
It cannot grant permission, install a migration, issue a receipt or start a writer.

## Why the retained reader matters

The older five-state reader cannot materialize the stored sixth state. First
prepare a six-state reader that preserves the original five-state semantics and
can replay historical receipts. Verify it on the original database before
the writer release. Keep that complete release available for rollback.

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
an independent owner must protect the intent and high-water record outside
the deployment backup domain, and the controller must recheck its existing
guards before any action. No enrollment ticket grants migration authority.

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
a retained version and rollback package, a verified backup boundary,
and fresh writer and drain checks under the same lock. It must keep
existing managed-writer and schema checks. A historical receipt cannot
supply those checks.
