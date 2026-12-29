# Target-branch deployment

A protected branch under targets/ identifies an environment. The deployment controller
polls that branch and reads promotion.json from each new commit on its first-parent
history. Only the target branch is fetched on unchanged polls. A new promotion
requires a fresh fetch of main for source authorization. The first run uses the head
of the target branch. Keep one complete promotion
record per commit and protect the branch from force-pushes and deletion.

The record contains target, sourceSha, version, and rollbackContract. Use a 40-character
source SHA already reachable from the current origin/main. The contract identifies a
deployment whose schema, data, and runtime settings are compatible with its rollback
image. Review the contract before promoting a new release. The runner checks the new
source against the configured migration baseline and rejects SQL migration changes.
The source tree on the target branch has no role in the build.

## Release stages and test evidence

1. Collect related small changes locally. Verify the combined affected scope
   once the batch is ready, then merge the verified batch into `dev`. Routine
   integration leaves the production target untouched. The repository
   maintainer owns the candidate and evidence list and coordinates test
   ownership across agents.
2. Once the first milestone for tenant, role, and data isolation is ready, pin
   one candidate and run its complete acceptance in an isolated environment.
   Include the tenant and role matrix, migration rehearsal, and rollback. Report
   the result before deciding the production host, exposure, or rollout.
3. After a separate release decision, the authorized release owner records the
   approved source on the protected target branch. The controller handles
   apply, health gates, and rollback. After deployment, verify the live version,
   health, smoke checks for affected behavior, and the retained rollback.
   Handle urgent fixes or production incidents as separate releases.

Each test receipt records the candidate Git tree, tested inputs and scope, test
commands, dependencies, relevant configuration and fixtures, execution
environment, outcome, and a stable evidence reference. Record CI duration and
token usage when measurable. Keep private details and credentials out of the
receipt.

Reuse a successful receipt when the tested inputs and conditions are equivalent.
A different branch, PR, or commit ID alone does not require a repeat. When the
tree differs, compare the affected inputs and record why the receipt still
applies. Recheck the affected scope when code, dependencies, configuration,
migrations, or execution conditions change. Follow required branch checks.
Review and promotion can cite the same receipt. Isolated milestone acceptance
adds the integration, isolation, and rollback evidence the candidate still needs.

Report merged changes, verified scope, and actual deployment status separately.
Include the count of reused receipts and repeated runs, with the reason for each
repeat. Report CI duration and token usage when they are available.

## Configure the controller

Install Invoke-TargetDeployment.ps1 and TargetDeployment.Transaction.ps1 together in a
directory writable only by the deployment account and trusted administrators. Keep the
configuration, deployment journal, and retained image tags under the same ownership.
Use PowerShell 7.4 or later, Git, Docker, and Docker Compose with support for up --wait.
Use a scheduler that ignores overlapping runs and has a time limit longer than the
combined build, apply, and rollback budgets.

The runner JSON lists repository, targetBranch, stateDirectory, schemaBaselineSha,
rollbackContract, buildSeconds, applySeconds, rollbackSeconds, and groups. A group has
a Compose project name, an absolute project directory, ordered Compose files, an
optional envFile, and a list of services. Each service supplies its Compose name and
a Dockerfile path relative to the approved source root. Select existing single-replica
services with health checks. Include the actual ordered Compose configuration for
each group and give the scheduler the same Docker context and account as the
validated setup.

Run the controller with Invoke-TargetDeployment.ps1 -ConfigPath <path>. Its output has
the target revision, status, and stage. Persist this limited status output for
operations. Keep host configuration, health credentials, and detailed runtime logs
in authorized storage.

## Schema changes

Before recording a promotion, compare the proposed source with the deployment
controller's configured schema baseline.

```powershell
git diff --name-status $SchemaBaselineSha $SourceSha -- src/Memory.Infrastructure/Sql/Migrations
```

If this lists changes, keep the promotion off the automated target branch while
the schema rollout is reviewed. Capture the migration ledger before and after
the upgrade, and verify that the retained rollback application remains
compatible with the resulting schema. The controller can accept the source
after the deployment owner configures a baseline with the approved migration
set and confirms the rollback contract.

The Scheduled Governance history query can use the optional audit run index.
Create it on the database under the authorized maintenance procedure with
`psql -X -f tools/deployment/create-governance-audit-run-index.sql`.
Use autocommit mode and allow time for the concurrent PostgreSQL index build
to complete. The script verifies the definition and validity, including on
retry. An interrupted build can leave an invalid same-name index. Inspect
the catalog before removing an invalid index and retrying. The application
continues to read the same evidence without this index. An application
rollback can leave the index in place.

## Failure handling

For a release that introduces versioned Work Item editing, verify how the
controller will protect Work Item and checklist data if it must restore an
older writer. When the retained writer needs read-only editing, the operator
can enable and verify the PostgreSQL guard with these commands against the
approved maintenance database.

```text
psql -X -v work_item_rollback_mode=enable -f tools/deployment/work-item-rollback-read-only.sql
psql -X -v work_item_rollback_mode=verify -f tools/deployment/work-item-rollback-read-only.sql
```

For automatic rollback, provision a trusted PowerShell script beside the
controller and set `beforeRollbackScript` to its filename. The controller
passes `RetainedSourceSha`, `CandidateSourceSha`, and `TargetRevision` to the
script, and requires pinned identities for all three. Use those identities to
decide whether the retained release needs the guard. Run both calls before
returning success for an older writer. Return a nonzero exit status if
preparation or verification fails. The controller latches
`RollbackPrepare` without starting the retained writers on failure.
The script runs on every rollback attempt, including recovery after an
interruption. Keep it idempotent and provision it only in the controller's
restricted directory. Allow up to 30 additional seconds for the script in
the scheduled task's time budget.

For a rollback limited to one promotion and one Docker PostgreSQL container,
use `Prepare-WorkItemRollback.ps1` as the preparation script. Install it
beside the controller and the SQL guard. Create a protected
`work-item-rollback-preparation.json` in that directory with
`retainedSourceSha`, `candidateSourceSha`, `targetRevision`,
`postgresContainerId`, `database`, and `databaseUser`. Use the full container
ID and a database account already authorized for the guard. The script
requires a matching promotion and running container and uses existing local
PostgreSQL authentication without prompting for credentials. Review the
configuration when preparing another promotion or after container replacement.
Keep the guard enabled until compatible writers are healthy and the operator
has verified the Work Item revision and proposal evidence. Then run the same
script with `work_item_rollback_mode=disable`. The guard applies to Work Item
and checklist writes, including cascades. It preserves reads and unrelated
table writes. See the [Work Item editing rollout contract](work-item-editing-core.md#rollout-and-rollback).

### Rollback to five-state Work Item readers

A write guard cannot make an older reader understand a persisted
`InDevelopment` value. Before allowing the first such write, the release
owner must retain a tested fallback that can read all six states, including
history and replayed receipts. Keep the five-state release in place until
that fallback is available.

For a proposed return to a five-state reader, drain all writers, verify the
existing rollback guard and keep it active through the switch. On the writer
database, use the existing authorized operator connection to run
[`psql -X -f tools/deployment/check-work-item-definition-compatibility.sql`](../tools/deployment/check-work-item-definition-compatibility.sql).
Require exit zero and `WorkItemDefinitionSnapshotCompatible`. This manual
check covers the stored definition fields at one snapshot. It does not
verify the guard, pending requests, binary identity or reader health.
Repeat after any intervening writes. The controller does not invoke it.

On failure or uncertain coverage, stop the downgrade and recover the last
verified six-state reader with the guard still enabled. Preserve the data,
migration history and immutable receipts. Do not map the new state to
`ReadyForDevelopment` or change an item's execution status. Reopen writes
only after the release owner verifies the compatible reader and replay.

For a rollback from a release that can issue managed-object reclaim claims,
call `Confirm-ManagedReclaimRollbackAdmission.ps1` from the protected rollback
preparation script before applying retained images. First stop any stale apply
process, prevent writer starts, and drain the candidate worker and its storage
operations. Keep the writer-start fence held through retained Apply. The
admission check covers a single Compose `worker` and `postgres` container.
An extra worker, a worker that did not exit cleanly, or an enabled restart
policy blocks admission.

Beside the guard, provision a protected `managed-reclaim-rollback-preparation.json`
with `retainedSourceSha`, `candidateSourceSha`, `targetRevision`,
`composeProject`, `workerContainerId`, `postgresContainerId`, `database`, and
`databaseUser`. Use full container IDs and an existing database account with
read access to the claim table. Any durable claim blocks rollback, including a
claim with no attempt or an expired lease. A missing table or an ambiguous
database response also blocks rollback. This check reads database and
container state. The controller owns the writer fence and must also preserve
any other applicable rollback checks.

The controller integration in `TargetDeployment.ManagedReclaimCutover.ps1`
checks the promotion plan against both release descriptors before clearing
stale apply processes. It then finds the one Worker whose image matches the
release journal, disables its restart policy, and waits for it to exit. It
passes the observed full Worker ID to the admission check in memory. If the
check fails, the stopped Worker stays stopped and the transaction latches.
After retained Apply and verification, restore the planned restart policy only
for the verified, healthy retained Worker. Both calls belong inside the same
release lock.

The controller first builds locally tagged images and verifies the current running
image identities and health. It saves a recovery journal before applying changes. It
starts only the listed Compose services. If apply fails, health is missing, or the
deadline expires, the controller stops the previous Compose client and reapplies
the retained images using a separate deadline. It verifies the restored image IDs
and container health. After a settled run it keeps the retained rollback image tags
and generated overrides still referenced by containers or configured Compose inputs.
An interrupted transaction is recovered before the next
promotion is considered. A rollback failure preserves the journal and latches the
controller. Inspect the live images and the journal before operator recovery.

### General Gateway cutover

The runner supports an optional `generalGatewayCutover` with the Compose
`project`, the protected controller `script` basename beside the runner, and its
uppercase SHA-256 `sha256`. The group still lists `chatgpt-gateway` for image
builds and retention. Once enrolled, its service is excluded from the generic
Compose replacement. Keep the dedicated Automation Gateway on its existing route.

The protected controller runs on the same host within the release lock:

| Operation | Required behavior |
| --- | --- |
| `Observe` | Report `Primary\|sha256:…` or `Secondary\|sha256:…` from the active ingress generation and the owned container, including when that container is unhealthy. |
| `Verify` | Confirm the expected slot and image, direct readiness and the ingress response from that slot. |
| `Stage` | Retain the active peer and refuse to reuse a slot while an old ingress worker can still reach it. Start the inactive slot at the exact image and verify its routes and shared OAuth state. |
| `Switch` | Verify the active peer is unchanged, switch the ingress after the candidate is ready, and confirm the live upstream. Keep the peer serving requests accepted by old workers. |
| `Restore` | Verify the retained slot and switch back if the journaled peer became active. Treat the verified retained slot as an idempotent success when already active. Retain the peer while its requests drain. |

The controller receives `-Operation` on every call, `-Slot` and `-ImageId`
except on observation, and `-PeerImageId` and `-Revision` for mutations.
Only observation returns the slot and image on stdout. The first enrollment
requires the live ingress to match the owned primary Compose service. The
runner journals both slots and the controller digest before staging and
refuses recovery if the enrollment or controller digest changed mid-release.
Recovery verifies the observed route and image against this journal before
running any rollback preparation.
If staging cannot proceed while the original slot is still verified as active,
the target remains eligible and the runner reports `Busy` at `Stage`. Ordinary
services and rollback preparation do not run during that deferral.

Install and verify the protected host controller, both slot definitions, the
ingress probe, and compatibility across the actual retained and candidate
versions before enabling the setting. The public endpoint remains the same
throughout. See [Nginx route ownership](context-hub-public-nginx.md) for the
General and Automation route boundaries. Keep OAuth POST retries disabled.

The protected host controller can use
[`TargetDeployment.GeneralGatewayNginx.ps1`](../tools/deployment/TargetDeployment.GeneralGatewayNginx.ps1)
for Nginx observation, slot admission, switching, and restoration. The
controller supplies the full Nginx container ID, the private address of
each verified General Gateway container, the expected public MCP URL,
the bootstrap generation, and the absolute path of its durable drain
record. Manage both slot addresses under the same host ownership as
the gateway containers so that no unrelated container can take a live
route's address.

Load the single managed `/etc/nginx/contexthub-general-active.inc`
from the HTTP context and route the General endpoints through the
upstream it defines. The directory must support atomic replacement.
The include provides a loopback-only observation listener on its
configured port. Bootstrap from the verified Primary route. Retain
the drain record with the release journal. A later Nginx master change
requires reconciling the active route and workers before re-enrollment.
The controller must run slot admission before staging and retain both
containers while an earlier Nginx generation can still reach either.
At first enrollment, the controller may stage an absent Secondary at
its reserved, unoccupied address while workers that served Primary
drain. This requires the original Primary generation and no recorded
switch. Later staging retains the normal drain admission.
Normal switches check HTTP 200, public resource identity, and the RSA
public parameters on both slots.

#### Enrolling the host controller

Provision a dedicated internal ingress bridge with a nonoverlapping
IPv4 subnet and an explicit dynamic allocation range. Reserve the two
General Gateway addresses outside that range. Attach the retained
General Gateway and Nginx without recreating either, and verify that the
attachment preserves their default routes and trusted proxy behavior.
Record the bridge and Nginx full container identities. General-only
enrollment retains the existing dedicated Automation endpoint and network.

Install [`Invoke-GeneralGatewayCutover.ps1`](../tools/deployment/Invoke-GeneralGatewayCutover.ps1)
beside the protected deployment runner and its three controller modules.
Supply a protected `general-gateway-host.json` containing `settings`,
the `composeAdapter` script basename and `pinnedScripts` SHA-256 entries
for the adapter and the three modules. Replace the enrollment placeholder
in the installed entry point with the exact JSON hash. Pin the resulting
entry-point hash in the runner's `generalGatewayCutover` setting.

The Compose adapter receives `Command`, optional `OverlayJson`,
and `Revision`. Preserve the existing runner's Compose authority and
tracked client lifecycle. Support the uninterpolated, unresolved
`config` command, the exact scoped `ps` inspection, and the single
inactive service `up` with the pinned image. Keep the ordinary Compose
inputs unchanged. Materialize an overlay only within the protected
workspace, and retain it while a live Compose container still refers to it.
Do not log the rendered model or resolve environment files when cloning
the Secondary definition.

The host settings identify the Compose project, network key, actual
network name and ID, reserved `Addresses` for `Primary` and `Secondary`,
and `SecondaryAlias`. The nested `Edge` values identify the Nginx
`ContainerId`, include and fence paths, `ProbePort`, `BackendPort`,
`BootstrapGeneration`, and `PublicMcpUrl`. Use the current owned Primary
to verify enrollment before enabling automatic staging.

#### Enrolling Automation alongside General

Install a separate pinned copy of the cutover entry point for Automation,
using the hash of `automation-gateway-host.json`. Set that manifest's
`Edge.Surface` to `Automation` and its public resource path to
`/mcp-automation`. Give it distinct slot addresses, include and fence
paths, and a probe port on the same Nginx container as General.

Set `automationGatewayCutover` with the installed script basename,
SHA-256 and Compose project. Both installed controllers must report the
same versioned slot contract and Nginx identity. Enroll during a settled
release with a verified owned Automation Primary. The runner journals both
routes before staging, verifies both before settling, and checks both
journaled identities before restoring either. A release that uses enrolled
Automation slots requires its enrollment for recovery. General-only
rehearsal remains available on General-only enrollment.

#### Rehearse restoring the retained Gateway

Run a rehearsal only after a release has settled and both General Gateway
slots are healthy. Review that the retained Gateway can serve the live
database and current authorization contract during the rehearsal without
rollback preparation, schema changes, or ordinary service rollback.

The deployment owner records the approved pair in the protected controller
configuration under `generalGatewayCutover.rehearsalApproval`. Set
`activeImage` and `retainedImage` to the exact distinct `sha256:` image IDs
in the settled `lastGood.generalGateway` and `previousGood.generalGateway`
records. The runner verifies that both records and the installed cutover
entry point match the current enrollment pin.

Invoke the enrolled runner with the same configuration and deployment identity
used by the scheduler. Supply a new UUID and both approved image IDs.

```powershell
./Invoke-TargetDeployment.ps1 -ConfigPath $ConfigPath `
    -GatewayRehearsalId $RequestId `
    -ExpectedActiveGatewayImage $ActiveImageId `
    -ExpectedRetainedGatewayImage $RetainedImageId
```

The rehearsal records its intent before routing General Gateway traffic to
the retained slot. It verifies the retained Gateway, restores the original
active slot, and verifies the settled deployment. It leaves release selection,
Compose service versions, the Automation route, and the database unchanged.
The runner does not retry OAuth POSTs.

If the procedure is interrupted, the next supported poll or rehearsal call
uses the durable journal to restore the original slot before processing a
promotion. Use the original request ID to read the outcome of a retry. Keep
the approved pair and controller configuration available until the journal
settles. Review the result before starting another rehearsal.

When a protected installation wraps this runner or hosts its own runner,
wire the rehearsal and recovery callbacks inside the same release lock used
by the scheduler, before promotion processing and cleanup. Install the
journal reader and runner while the deployment is settled. Preserve the
settled journal and its enrollment pin. An installation can leave the pinned
cutover dependencies in place and deploy the rehearsal-aware transaction
module separately for the scheduler-facing runner. Every scheduled and manual
entry point must recover an interrupted rehearsal before starting deployment
work. Earlier runner versions may not be used while a rehearsal is pending.

Use an isolated project to exercise process errors and timeouts. Verify production
Compose inputs, a compatible source and schema, and the deployment account before
enabling production. The automated rollback restores application images. It cannot
reverse PostgreSQL migrations or undo data writes.
