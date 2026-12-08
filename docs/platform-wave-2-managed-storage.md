# Platform Wave 2 managed storage foundation

Wave 2 adds the provider-neutral storage, encryption, and transfer foundations. It does not add the Managed Files, DLP, Secrets, Dashboard, or AgentExecution resource-integration domains and does not remove the legacy Artifact contract.

## Security boundary

- External callers receive only `ManagedObjectRef`, `CapabilityId`, a one-time bearer capability, and ContextHub `/api/transfers` paths. Provider identity, endpoint, container, storage key, direct URL, and provider errors are internal.
- Managed File content uses a random 256-bit DEK per managed object. Each chunk is encrypted independently with AES-256-GCM, a random 96-bit nonce, a 128-bit authentication tag, and AAD binding the tenant, project, object, encryption generation, chunk index, plaintext length, and schema.
- The object store receives ciphertext only. Nonces, tags, ciphertext checksums, wrapped DEKs, and versioned crypto metadata are persisted in PostgreSQL.
- DEKs are wrapped by a separately configured Managed File KEK. KEKs are supplied through the deployment secret environment and are not stored in PostgreSQL, the object store, or the managed-object volume. The `Secret` security-domain enum is reserved only to prevent accidental key/retention-domain reuse; Wave 2 does not implement Secrets.
- KEK rotation rewraps the 32-byte DEK. It does not rewrite large ciphertext objects. Algorithm/schema generation changes remain a separate future background re-encryption operation.
- Decryption is bounded to one configured chunk buffer, and plaintext/ciphertext working buffers are zeroed best-effort before return to the pool.

This is Managed Processing Encryption: TLS terminates at ContextHub, authorization is evaluated, and ContextHub decrypts bounded chunks for an authenticated response. It is not ContextHub-blind E2EE.

## Transfer contract

The REST-only binary path is rooted at `/api/transfers`:

- `POST /api/transfers/uploads` creates a staged object and upload capability.
- `GET /api/transfers/{sessionId}/status` reads upload progress and committed chunk indexes under the original capability.
- `PUT /api/transfers/{sessionId}/chunks/{chunkIndex}` accepts one exact bounded chunk. Required headers are `X-ContextHub-Capability`, `X-Transfer-Revision`, `X-Request-Id`, and `X-Content-SHA256`.
- `POST /api/transfers/{sessionId}/complete` atomically finalizes a complete chunk set.
- `POST /api/transfers/downloads` creates a range-limited download capability for a ready logical object.
- `GET /api/transfers/{sessionId}/content?offset=...&length=...` authenticates and streams only the requested logical plaintext range.
- `DELETE /api/transfers/{sessionId}` revokes a session for an authenticated caller with `memory:write` and access to the session's tenant, owner scope, and project.

Before a range response begins, a storage outage returns `503 StorageUnavailable`, a missing stored chunk returns `409 ContentMissing`, and verified content corruption returns `409 IntegrityFailure`. Each problem is uncacheable and omits provider details. If any of these failures occurs after bytes have started, the server aborts the stream. The failed range leaves the download receipt and byte accounting untouched.

Capabilities are random bearer values; only SHA-256 hashes are persisted. The stored binding includes tenant, owner/actor, project, optional agent/execution, logical object, operation, purpose, expiry, revision, encryption generation, byte limit, sustained byte-rate limit, and concurrency limit. A bounded first-chunk/range burst is allowed, after which the persisted session rate is enforced. Database advisory locking serializes each session. Foreign, expired, revoked, stale-revision, over-limit, and mutated-replay requests fail closed.

An exact retry of a committed upload chunk or completion uses the original request ID and expected revision. It returns the committed operation's revision and byte count with `replayed=true`, including after upload completion, while the original capability is still authorized and unexpired. A new upload operation requires an active session and the current revision. Download range request IDs remain single-use.

### Upload progress and recovery

An authenticated client that still holds the original upload capability can call `GET /api/transfers/{sessionId}/status?limit=64` with the `X-ContextHub-Capability` header. The response is uncacheable and contains `sessionId`, `state` (`Active` or `Completed`), `revision`, `usedBytes`, `totalBytes`, `expiresAt`, `committedChunkIndexes`, `nextAfterChunkIndex`, and `plaintextSha256`. The digest is null during upload. A completed Ready object returns the SHA-256 recorded at upload completion. This is the recorded result of completion, independent of any later ciphertext audit.

The server returns committed indexes in ascending order. The default limit is 64 and the maximum is 128. When another page is available, pass its `nextAfterChunkIndex` as `afterChunkIndex` along with the first page's `revision` as `expectedRevision`. If the revision changes between pages, the response is `409 UploadStatusRevisionChanged`. Restart from the first page to assemble a single-revision view. Session expiry, revocation, and unavailable or reclaimed objects yield an empty 404. This read consumes no transfer quota and exposes no capability, internal object ID, or provider information.

Use the returned revision for a new chunk operation and keep each original request identity for exact retry. An unknown upload initialization result cannot be recovered through this endpoint if the initialization response carrying the session ID and capability was lost.

Upload initialization consumes an exact request identity within its authorized scope. Concurrent retries in the same project and purpose create one object and one session. A consumed initialization returns an uncacheable `409 UploadInitializationConsumed` without returning the session ID or bearer again.

Set `MANAGED_TRANSFER_MAX_ACTIVE_UPLOAD_BYTES_PER_OWNER_PROJECT` to cap the sum of declared bytes in unexpired active upload sessions for each tenant, owner and project. The default `0` disables the cap. Both upload entry points apply the same cap when they need to create a session. An over-quota request returns `429 UploadQuotaExceeded` and can retry the same request identity when capacity is available. Completion, expiration and revocation release the reservation. Stored files and download sessions do not consume this quota.

### Logical FileVersion download initialization

Trusted transport clients can initialize a download without receiving or supplying an internal object reference:

`POST /api/files/{fileId}/versions/{fileVersionId}/downloads`

The JSON body contains `projectId`, `purpose`, `idempotencyKey`, and optional `agentId` / `executionId`. An explicit project and nonblank purpose/request identity (each at most 200 characters) are required. The exact version belongs to the supplied file; a missing or inaccessible old pin never falls back to the current version. Deleted files, versions awaiting scanning/rescan, inaccessible references and denied downloads return the same empty 404.

The Application use case resolves the internal object from the exact version under the existing tenant, owner/admin/service-actor and project boundary. It then invokes the existing download service, which separately checks the object's tenant/owner/project and ready state, the version's Ready/NeedsRescan state, classification/purpose and effective `download` right. Content reads of an unassigned linked file version, including range reads and size/hash checks, require the authenticated original uploader. This does not add cross-project sharing, substitute a metadata right for content authority, bypass quarantine, or change hold/deletion policy.

The response contains `fileId`, `fileVersionId`, `sessionId`, `capabilityId`, the newly issued `capability`, `operation`, `revision`, `chunkBytes`, `maxBytes`, `expiresAt`, and the ContextHub-owned `resourcePath`. It omits the internal object reference, encryption generation, storage locator, content hash and access-audit details. Byte limits are returned only after download authorization, following the existing transfer contract; this does not establish a general metadata size/hash reader policy. Responses use `Cache-Control: no-store`; clients must keep bearer material out of chat, telemetry and logs. The capability is used only with the existing authenticated content/range endpoint and its revision/request headers.

Initial download creation records its request identity on a new session. Repeating initialization creates a different session and bearer, so treat a lost response as an unknown outcome. Upload recovery applies to upload sessions with their original capabilities.

Migration `062_managed_download_file_version_pin.sql` saves the validated FileVersion ID on new download sessions. Before each range sends bytes, the server rechecks the object, exact version, file lifecycle, classification, rescan state, purpose and effective download right, in addition to the existing capability checks. A missing or inaccessible pin is rejected. Earlier sessions without a pin still work for unlinked managed objects. Once an object has any linked FileVersion, an unpinned session must be replaced with an authorized version-pinned session. The check applies to new range requests. It does not interrupt a stream after bytes have started or establish Production acceptance.

## Lifecycle and recovery

`Staged`, `Ready`, `Orphaned`, `Missing`, `Corrupt`, and `Tombstoned` are explicit metadata states. The worker reconciliation hook marks expired staged objects as orphaned and detects missing ready chunks. Store outages fail the run without treating unavailable data as absent. Restore requires all three authorities: ciphertext chunks, PostgreSQL encryption metadata including the wrapped DEK, and the matching external Key Authority version.

Worker processes publish reconciliation attempt counts and elapsed time through the `ContextHub.ManagedStorage` .NET meter. Its labels identify the check and outcome. Completed checks also report aggregate object, chunk, and byte counts grouped by a fixed result kind where applicable. Ciphertext totals are emitted when the worker confirms a durable pass completion. Metrics collectors can subscribe to this meter on each worker.

The worker also logs a warning when the presence check confirms newly missing objects, or when a committed ciphertext pass reports missing chunks, integrity failures, or invalid manifests. These warnings describe completed checks and contain aggregate counts. Routine orphan cleanup and deferred ciphertext objects do not raise the severity of an otherwise healthy check. A metrics observer failure does not replace the audit outcome in the logs.

Transfer processes publish the `ContextHub.ManagedStorage.Transfer` .NET meter. Subscribe on the process handling uploads or downloads. `contexthub.storage.transfer.attempts` and `contexthub.storage.transfer.attempt.duration` report counts and latency in milliseconds by `operation` (`upload_chunk` or `download_range`) and `outcome` (`succeeded`, `replayed`, `cancelled`, `timeout`, or `failed`). `contexthub.storage.transfer.committed.bytes` reports acknowledged plaintext bytes by operation after the transfer owns and completes its transaction. Replayed uploads, incomplete transfers, and caller-owned transactions do not increment the byte counter. Download bytes are counted at the transfer service boundary. To measure client delivery, use HTTP response telemetry.

Set `MANAGED_TRANSFER_LEGACY_PHYSICAL_RECLAMATION_ENABLED=false` and recreate the workers to stop the legacy file-primary deletion and expired staged-object cleanup paths. Workers still reconcile transfer session expiry, check ready chunks, and repair file projections and tags. Confirm that every old worker has stopped before treating physical reclamation as drained. The setting defaults to `true` and is independent of the claim-based worker.

The worker can also verify stored ciphertext against each chunk's recorded length and SHA-256. Set `MANAGED_TRANSFER_CIPHERTEXT_AUDIT_ENABLED=true` after managed storage is enabled and the legacy reclaim workers have stopped. The audit defaults to off. It scans available Ready managed-file objects and saves a continuation in PostgreSQL. Each tick limits candidate objects, chunks, read bytes, and time. A storage outage retains the failed chunk's position for retry. The audit reports aggregate observations and leaves file and transfer states unchanged. It checks ciphertext only and needs no decryption key. A finished pass covers the observed range through its captured upper bound. Newly Ready objects and objects changed during a pass are eligible for later passes.

Migration `046_managed_storage_encryption_gateway.sql` creates only additive Wave 2 tables. It does not rewrite artifacts or expose provider mappings. Wave 7A later replaced the legacy Artifact/ObjectRef surface with logical Managed File contracts; see [Platform Wave 7A breaking cutover](platform-wave-7a-breaking-cutover.md).

## Managed File usage

Dashboard administrators can read `GET /api/dashboard/operations/managed-file-usage`. An optional
`projectId` selects one project. An omitted selection covers the projects visible to the credential
in its tenant. The response is a point-in-time aggregate from the PostgreSQL ledger.

| Bucket | Count and bytes |
| --- | --- |
| Ready objects | One plaintext length for each ready Managed File object. |
| Live versions | One plaintext length for each uploaded, non-deleted version of a project-assigned file. Shared objects count once per version. |
| Active uploads | Declared and received bytes from unexpired upload sessions on staged objects in the current encryption generation. |
| Primary deletion | One plaintext length per object with a pending or confirmed deletion receipt. A failed attempt can leave an object in the Ready and pending buckets. |

These buckets report distinct ledger states and can overlap. A confirmed primary deletion uses the
object tombstone and a matching file deletion receipt. Backup expiry and provider-reported capacity
have separate sources of evidence.

## Deployment configuration

Managed storage is disabled by default. Enabling it requires the managed-object volume and a deployment-secret KEK:

```text
MANAGED_STORAGE_ENABLED=true
MANAGED_FILE_KEK_CURRENT_ID=v1
MANAGED_FILE_KEK_V1_BASE64=<32 random bytes encoded as base64 from the secret authority>
```

`v2` is available as a bounded rotation slot. Keep the old version present until every DEK has been rewrapped and recovery rehearsal has passed. Never place real KEKs in `.env.example`, appsettings, Git, PostgreSQL, or the managed-object volume.

To rewrap an authorized project's existing file data keys, configure the new current KEK and keep the source KEK available. A client with `security:manage` can call `POST /api/files/key-rotation/preview` with `projectId`, `sourceKeyId`, and `targetKeyId`. The response counts objects that still depend on the source key and objects that can be processed. Objects claimed for reclamation remain in the dependency count while they are eligible for recovery.

Send the same fields to `POST /api/files/key-rotation` with a new UUID `requestId` and a batch `limit` between 1 and 32. The server verifies that the target matches its configured current KEK, rewraps the batch, and commits the audit receipt with the wrapped keys. On an uncertain result, retry the same request ID and fields to retrieve that original receipt. Use a new request ID to process the next batch. A batch conflict leaves its metadata unchanged. Use a fresh preview to check current dependencies. Check other projects and all retained recovery points before retiring a historical key.

## Verify managed-file recovery

A managed-file backup needs the PostgreSQL metadata, the corresponding ciphertext chunks, and the historical KEK versions referenced by that metadata. Keep the keys in the deployment's secret authority. The metadata backup includes the wrapped data keys and the logical FileAsset and FileVersion records needed to authorize a read.

Exercise recovery in isolation. Verify the exact logical version can be downloaded and compare the reconstructed plaintext digest. Check that missing metadata, missing or damaged chunks, and an absent or incorrect KEK prevent a successful read. Restore the valid chunk from the backup before verifying the digest again.

KEK rewrap updates the wrapped data key while preserving the ciphertext. Rehearse both sides of the rotation. A metadata backup from before rewrap still needs its historical KEK. The post-rewrap backup needs the newer KEK. Retain the key required by every recovery point still in the backup retention window.
