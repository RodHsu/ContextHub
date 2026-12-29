# Release authority candidate

This package supplies a dedicated PostgreSQL authority schema and a credential-free PowerShell client. It is an integration candidate. Existing release wrappers do not import it automatically. Production admission stays closed until the independent provider, lifecycle guards, exact wrapper versions, drain and rollback have been verified together.

## Provider boundary

Bootstrap `EnrollmentAuthority.sql` once in an empty dedicated database named `ctx_release_approval`. Initialization refuses existing capability roles and requires a reviewed migration for subsequent changes. A trusted provider administrator owns bootstrap credentials. The schema owner is a NOLOGIN role. Grant issuer and broker capability groups to separately provisioned limited login identities. Neither capability grants table writes, ownership, role creation or administration. Issuer credentials and provider restore controls must be outside the deployment principal's control.

Only the issuer begins or closes a window, issues operation-specific grants and revokes unused grants. Beginning a window increments the retained epoch and revision, invalidating all older windows. Each successful consumption advances the revision and invalidates unused grants from the previous revision. A matching Complete grant is required before a Reopen grant can be issued. Reopen closes the window. Prefix 0 and prefix 4 are distinct authorized terminal states.

Every mutating API rejects sessions unless synchronous_commit, fsync and full_page_writes are on. The trusted broker must own its connection and transaction until commit. Deployment callers must not receive arbitrary SQL sessions or the broker's database credential. A caller who controls an arbitrary SQL transaction can change its settings after a procedure returns. A role grant alone does not enforce the fixed broker protocol.

This schema cannot detect restoration of its own entire provider state. Keep its state outside deployment snapshots. Provider backup and disaster recovery require their own approved revocation and re-enrollment procedure. The schema does not inspect deployment files or prove that a principal is an independent operating-system identity.

## Binding and controller integration

The issuer independently verifies the target and artifacts before granting a window. `Get-EnrollmentAuthorityBinding` requires all 20 named fields. IDs and policy strings retain their exact values. SHA256 fields must be exactly 64 ASCII hexadecimal characters, with no leading or trailing characters, and become uppercase. Field names use ordinal order. The preimage is the version string followed by key/value strings encoded by BinaryWriter using strict UTF8 and length prefixes. The controller and issuer must pin the same client implementation.

The binding includes host, target, tenant, actor, transaction, authority, window policy, route, old/new catalog, controller, manual launcher, lock, installer, recover, registration, rollback, SQL, client and provider library. Scope approval alone does not validate these artifacts. The protected controller must read and verify them under the real shared release mutex before consumption and again before changing files or reopening admission.

`Invoke-EnrollmentAuthorityGrant` uses typed parameters and requires two distinct, exclusively owned open database connections without an ambient or caller-owned transaction. Both must use the dedicated database and the same data source, and both must return the independently pinned ProviderId from the protected manifest. That identifier must be verified through the authenticated provider transport. Restoring a provider clone with the same identifier remains outside this identity check.

The client starts its own ReadCommitted transaction on each connection before consuming anything. The primary sets local synchronous_commit to on and commits before confirmation. The confirmation transaction uses a new statement snapshot after that commit. The client rejects providers without fsync or full_page_writes. A separate connection must then see the exact committed receipt. Exceptions, unknown outcomes and false confirmation leave admission closed. Never retry consumption as a substitute for receipt recovery. An interrupted consumed operation needs a fresh issuer recovery decision.

Grant and window deadlines apply at consumption and confirmation. Expiration after consumption never makes the ticket reusable. The successful confirmation authorizes only that pending critical operation. The real mutex must cover confirmation, artifact revalidation and the immediately following operation. A delayed or resumed operation must obtain a fresh provider check before starting. Owner revocation affects unspent tickets; closing or replacing a window invalidates existing confirmations. Persistent admission after maintenance requires its own reviewed lifecycle integration. The short-lived confirmation API is not an indefinite release permit.

`Test-EnrollmentAuthorityAdmission` reads a separate terminal-state rule in its own fresh ReadCommitted transaction. A committed Reopen restores the existing release admission after maintenance, including after that one-time grant's deadline. This does not authorize another maintenance operation. Admission requires the same provider, epoch, window, binding, terminal prefix and latest revision. An owner close or a new maintenance window revokes it. The existing release policy and real shared mutex still apply to every callback. Production wrappers must explicitly integrate this query with their protected enrollment manifest and lifecycle checks.

Complete and Reopen are separate owner decisions. Keep the same mutex from settled-image validation through completion receipt verification and entry restoration. Preserve both old and new exact installer/recover pins. Do not treat this module as evidence that existing production wrappers already enforce those rules.

### Controller response candidate

`EnrollmentAuthority.Response.ps1` validates an already bounded response against expected values from protected enrollment and the current request. It requires all 11 fields, strict UTF8, integer types, canonical identifiers and exact request, ticket, provider, window, epoch, binding, action, operation and prefix. Unknown, duplicate, missing or mismatched fields are rejected. Process exit must match the existing entrypoint: zero for Accepted, Denied or Confirmed; one for Unproven. A minimal `Unproven` envelope cannot become a correlated acceptance.

The result separately reports `OperationAccepted`, `AdmissionAccepted` and `ReceiptConfirmed`. A receipt never sets either acceptance flag. These are classifications of a matching payload, not independent authentication or release authority. Only an authenticated, pinned transport that has observed bounded EOF, empty stderr and process completion may supply the bytes and exit code; this byte parser does not establish those transport properties. Callers must still enforce the current provider state, real release mutex, protected artifact pins and lifecycle rules. Never use the truthiness of the returned object as an admission decision, replay a response, or consume again after an unknown result. This module opens no transport or credential and is not imported by existing production wrappers. Its controller-side path and hash must be protected and included in the existing registration/artifact binding before integration.

## Focused validation

`EnrollmentAuthority.Protocol.ps1` defines the fixed input contract for the future broker entrypoint. One strict UTF8 JSON object must arrive with EOF within five seconds and at most 4096 bytes. Version 1 accepts exact, case-sensitive keys: `version`, `requestId`, `ticket`, `action`, `prefix`, and `operation` only for `Consume` or `Receipt`. IDs must be nonempty D-format GUIDs; .NET parsing normalizes surrounding whitespace. Consume and Receipt select only Install (prefix 0), Recover (prefix 0 through 4), Complete or Reopen; Complete, Reopen and Admission require terminal prefix 0 or 4. Duplicate keys, unknown keys, extra documents, comments and malformed encoding are rejected. Request IDs correlate responses; they do not authorize or make consumption automatically retryable.

Requests cannot supply SQL, credentials, connection settings, profile paths, provider identity, window, epoch or binding. The fixed executable must obtain those from its protected local profile, verify its actual operating-system identity and artifact pins, and create exclusively owned connections before dispatching to the client. The reader bounds its wait independently of whether the asynchronous stream honors cancellation. Actual SSH pipe behavior, process shutdown and parent-enforced deadlines remain separate host acceptance requirements.

`tests/Test-EnrollmentAuthorityProtocol.ps1` covers the new contract and bounded reader only, including a cancellation-aware stalled peer and the exact byte boundary. It requires no provider and does not replace real broker, identity or controller acceptance.

`tests/Test-EnrollmentAuthoritySchema.ps1` executes this schema and client against a fresh loopback PostgreSQL fixture. It checks group privileges, bound operations, rejection of caller-owned transactions, provider identity, committed visibility, two-session consumption, both Complete/Reopen terminal states, increasing epoch/revision, revocation, expiration and closed-window replay. It starts with an asynchronous broker session, proves raw consumption is refused, consumes through the client's synchronous transaction, immediately crashes and restarts PostgreSQL, then verifies that the acknowledged ticket stays spent. `tests/Test-EnrollmentAuthorityBinding.ps1` checks the client binding contract without a database. The existing model suites are separate evidence and need no repeat when unchanged.

## Fixed broker entrypoint candidate

`Invoke-EnrollmentBroker.ps1` accepts no command-line parameters and reads one request from stdin. It always reads `approved-profile.json` beside the fixed entrypoint. `EnrollmentAuthority.Broker.ps1` implements the profile, protected-file, credential-factory and dispatch boundaries. Neither file is installed or enabled by this repository.

```mermaid
flowchart TD
    A[Enrolled OS launcher and authenticated source key] --> B[Fixed entrypoint]
    B --> C[Protected profile and actual Windows token]
    C --> D[Artifact pins and bounded request]
    D --> E[CurrentUser DPAPI and owned TLS connections]
    E --> F[Fixed consume, receipt or admission client]
    F --> G[Exact correlated response]
```

The host must protect the entire executable tree and enroll the launcher, source key, runtime, environment and profile together. **Do not point production ForceCommand directly at this candidate before that enrollment.** .NET startup hooks or profilers can execute before PowerShell reaches its checks. An approved native or OS launcher must establish a trusted environment before runtime startup, set the absolute working directory and executable, disable profiles, reject arbitrary commands, and bound child lifetime and output. Checking environment variables inside the script is only defense in depth. Host-side enrollment, actual SSH token/source authentication and absence of alternate login paths remain unverified.

The protected profile contains exactly these fields: `version` (1), `machineName`, `expectedSid`, `providerId`, `windowId`, `epoch`, `port`, `databaseUsername`, `runtimeVersion`, `frameworkVersion`, `bindingFields` and `artifactHashes`. The binding object is the existing 20-field client contract. Artifact hashes use uppercase SHA256 and exactly these names:

| Name | Fixed relative path |
|---|---|
| Entry | `Invoke-EnrollmentBroker.ps1` |
| Broker | `EnrollmentAuthority.Broker.ps1` |
| Client | `EnrollmentAuthority.Client.ps1` |
| Protocol | `EnrollmentAuthority.Protocol.ps1` |
| Sql | `EnrollmentAuthority.sql` |
| Runtime | `runtime/pwsh.exe` |
| Npgsql | `driver/Npgsql.dll` |
| Logging | `driver/Microsoft.Extensions.Logging.Abstractions.dll` |
| DependencyInjection | `driver/Microsoft.Extensions.DependencyInjection.Abstractions.dll` |
| Credential | `broker-secret.bin` |
| ProviderCa | `provider-ca.pem` |
| SourceKey | `authorized_keys` |

The profile does not contain a password. Sql, Client and Npgsql hashes must agree with their existing binding fields. SourceKey pins the owner-controlled source registration file; hashing that file alone does not prove that a particular SSH login used it. The host owner must verify the corresponding fixed public-key-only configuration and bind its actor registration to this profile and window.

Protected files and ancestors require SYSTEM or Administrators ownership, no reparse points and no untrusted replacement or permission-changing rights. Leaf files additionally reject untrusted writes; the credential blob also rejects other readers. Read handles deny replacement and writes for the request lifetime. These conservative checks may reject an existing host layout; report the exact mismatch rather than changing ACLs to make the candidate pass. A user-owned developer checkout intentionally cannot pass enrollment.

The entry verifies its actual non-administrator Windows token, machine, process path, PowerShell and framework versions. Assembly pins are checked before loading; actual assembly locations, identities and file hashes are checked afterward. It then unprotects at most 4096 bytes of password through CurrentUser DPAPI, using the fixed entropy string `ContextHub.ReleaseBroker.Secret.v1`. Only the real broker identity with its loaded profile can provision that blob. This batch provisions no credential, certificate, user profile or login right.

The factory opens two distinct, non-pooled, non-enlisting connections to `127.0.0.1`, the protected port and dedicated database. TLS VerifyFull and the pinned local provider CA are mandatory; the certificate must cover that IP address. GSS encryption is explicitly disabled so it cannot supersede TLS validation. Startup Options are empty, but this alone does not override Npgsql's environment fallback. The entry and real factory explicitly reject any `PG*` process environment variable before credentials, drivers or connections are accessed. The launcher still must establish its allowlisted environment before starting the runtime; the script never clears variables and proceeds as a substitute for that protection. Provider TLS/bootstrap and actual credential provisioning remain future host work. Connection and command timeouts are bounded and error detail is disabled. The authenticated login, session role and protected username must agree. Besides rejecting privileged role flags and database ownership, the fixed capability query rejects additional role memberships, schema CREATE, direct authority-table or column access, and EXECUTE on authority routines outside the four broker APIs. No caller connection string, certificate callback, arbitrary SQL or issuer operation is exposed.

Malformed input, wrong identity/source, cancellation before dispatch and invalid pins cannot reach the factory. Cancellation after opening sessions but before the client call disposes both sessions. Cancellation or transport loss after consumption starts does **not** imply that the ticket remained unused. Accepted/Denied responses include the exact request, ticket, provider, window, epoch, binding, action, operation and prefix. An exception yields `Unproven` (with the validated request ID when available) and exit code 1, without exception text or secrets.

To investigate a lost response, send `Receipt` with the original ticket, operation and prefix, using a new correlation ID if needed. `Test-EnrollmentAuthorityReceipt` starts a fresh owned ReadCommitted transaction, marks it READ ONLY, verifies the provider and reads the existing exact `confirmed` predicate. It never consumes, issues or changes admission. A matching result yields `Confirmed`, not a new operation permit. A false or failed result yields `Unproven`; it cannot distinguish an unspent ticket from an expired, superseded or inaccessible receipt. Existing confirmation deadlines and window rules are preserved. Beyond that boundary an independent owner must investigate and decide recovery while admission remains closed. Do not retry consumption or treat a receipt lookup as authority to run an installer.

The offline broker tests use the actual non-admin local test token for identity checks and real CurrentUser DPAPI for corrupted-blob rejection. Explicit routing doubles exercise dispatch and committed-receipt-loss propagation; they are not a PostgreSQL or host-authentication acceptance result. No test substitutes a mock Windows identity for the production broker. The dedicated input-deadline test covers a stream that ignores cancellation; it is not a real SSH transport test. Existing SQL/client and parser suites remain separate, reusable evidence.

`tests/Test-EnrollmentAuthorityReceiptDispatch.ps1` covers only the added Receipt routing, exact correlation, READ ONLY request, provider mismatch, unavailable receipt and rejection before the factory. PostgreSQL TLS, direct-privilege rejection and post-disconnect receipt recovery require their own disposable provider evidence. These helpers do not establish that a deployed broker, key registration or production provider exists.

`tests/Test-EnrollmentAuthorityEnvironment.ps1` exercises the real factory's early `PG*` rejection with the actual local test token and without any credential or connection object. Host enrollment must also freeze authentication policy and the broker's user-profile certificate discovery locations. A successful local SCRAM/TLS fixture does not prove the actual SSH environment, user profile, default client-certificate lookup or host authentication policy.
