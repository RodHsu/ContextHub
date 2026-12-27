# Release authority candidate

This package supplies a dedicated PostgreSQL authority schema and a credential-free PowerShell client. It is an integration candidate. Existing release wrappers do not import it automatically. Production admission stays closed until the independent provider, lifecycle guards, exact wrapper versions, drain and rollback have been verified together.

## Provider boundary

Bootstrap `EnrollmentAuthority.sql` once in an empty dedicated database named `ctx_release_approval`. Initialization refuses existing capability roles and requires a reviewed migration for subsequent changes. A trusted provider administrator owns bootstrap credentials. The schema owner is a NOLOGIN role. Grant issuer and broker capability groups to separately provisioned limited login identities. Neither capability grants table writes, ownership, role creation or administration. Issuer credentials and provider restore controls must be outside the deployment principal's control.

Only the issuer begins or closes a window, issues operation-specific grants and revokes unused grants. Beginning a window increments the retained epoch and revision, invalidating all older windows. Each successful consumption advances the revision and invalidates unused grants from the previous revision. A matching Complete grant is required before a Reopen grant can be issued. Reopen closes the window. Prefix 0 and prefix 4 are distinct authorized terminal states.

Every mutating API rejects sessions unless synchronous_commit, fsync and full_page_writes are on. The trusted broker must own its connection and transaction until commit. Deployment callers must not receive arbitrary SQL sessions or the broker's database credential. A caller who controls an arbitrary SQL transaction can change its settings after a procedure returns. A role grant alone does not enforce the fixed broker protocol.

This schema cannot detect restoration of its own entire provider state. Keep its state outside deployment snapshots. Provider backup and disaster recovery require their own approved revocation and re-enrollment procedure. The schema does not inspect deployment files or prove that a principal is an independent operating-system identity.

## Binding and controller integration

The issuer independently verifies the target and artifacts before granting a window. `Get-EnrollmentAuthorityBinding` requires all 20 named fields. IDs and policy strings retain their exact values. SHA256 fields become uppercase hexadecimal. Field names use ordinal order. The preimage is the version string followed by key/value strings encoded by BinaryWriter using strict UTF8 and length prefixes. The controller and issuer must pin the same client implementation.

The binding includes host, target, tenant, actor, transaction, authority, window policy, route, old/new catalog, controller, manual launcher, lock, installer, recover, registration, rollback, SQL, client and provider library. Scope approval alone does not validate these artifacts. The protected controller must read and verify them under the real shared release mutex before consumption and again before changing files or reopening admission.

`Invoke-EnrollmentAuthorityGrant` uses typed parameters and requires two distinct, exclusively owned open database connections without an ambient or caller-owned transaction. Both must use the dedicated database and the same data source, and both must return the independently pinned ProviderId from the protected manifest. That identifier must be verified through the authenticated provider transport. Restoring a provider clone with the same identifier remains outside this identity check.

The client starts its own ReadCommitted transaction, sets local synchronous_commit to on and commits before confirmation. It rejects providers without fsync or full_page_writes. A separate connection must then see the exact committed receipt. Exceptions, unknown outcomes and false confirmation leave admission closed. Never retry consumption as a substitute for receipt recovery. An interrupted consumed operation needs a fresh issuer recovery decision.

Grant and window deadlines apply at consumption and confirmation. Expiration after consumption never makes the ticket reusable. The successful confirmation authorizes only that pending critical operation. The real mutex must cover confirmation, artifact revalidation and the immediately following operation. A delayed or resumed operation must obtain a fresh provider check before starting. Owner revocation affects unspent tickets; closing or replacing a window invalidates existing confirmations. Persistent admission after maintenance requires its own reviewed lifecycle integration. The short-lived confirmation API is not an indefinite release permit.

`Test-EnrollmentAuthorityAdmission` reads a separate terminal-state rule in its own fresh ReadCommitted transaction. A committed Reopen restores the existing release admission after maintenance, including after that one-time grant's deadline. This does not authorize another maintenance operation. Admission requires the same provider, epoch, window, binding, terminal prefix and latest revision. An owner close or a new maintenance window revokes it. The existing release policy and real shared mutex still apply to every callback. Production wrappers must explicitly integrate this query with their protected enrollment manifest and lifecycle checks.

Complete and Reopen are separate owner decisions. Keep the same mutex from settled-image validation through completion receipt verification and entry restoration. Preserve both old and new exact installer/recover pins. Do not treat this module as evidence that existing production wrappers already enforce those rules.

## Focused validation

`tests/Test-EnrollmentAuthoritySchema.ps1` executes this schema and client against a fresh loopback PostgreSQL fixture. It checks group privileges, bound operations, rejection of caller-owned transactions, provider identity, committed visibility, two-session consumption, both Complete/Reopen terminal states, increasing epoch/revision, revocation, expiration and closed-window replay. It starts with an asynchronous broker session, proves raw consumption is refused, consumes through the client's synchronous transaction, immediately crashes and restarts PostgreSQL, then verifies that the acknowledged ticket stays spent. `tests/Test-EnrollmentAuthorityBinding.ps1` checks the client binding contract without a database. The existing model suites are separate evidence and need no repeat when unchanged.
