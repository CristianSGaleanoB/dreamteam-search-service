# Controlled Search Index Reconstruction and Activation (US-037, US-047)

The workflow reconstructs an isolated v3-compatible generation from a bounded, immutable NDJSON snapshot. A signed Paperless snapshot can be activated in authoritative mode. An unsigned fixture can only be activated in a restricted mode for disposable Development loopback environments.

## Workflow and safety

1. An authorized operator supplies a run GUID, the corresponding isolated target name, a snapshot file, and its expected SHA-256 digest.
2. Search validates the snapshot header, manifest, every canonical US-024 UPSERT/DELETE event, unique event identities, and the completion marker. The source is copied to an immutable private temporary file and its exact bytes are digest-verified before event enumeration.
3. Search durably claims the single reconstruction slot in Valkey, then prepares a unique generation with temporary filtered read and write aliases. The existing public aliases and their target remain in place.
4. The coordinator applies each event through the revision-aware US-034 indexing operation. Events must exactly match the manifest; stale, conflicting, invalid, or retryable results fail reconstruction.
5. Search refreshes the replacement, checks physical count and every expected root/revision/deletion marker, then verifies read-alias visibility and that public aliases did not change.
6. Only a fully consumed and validated input is recorded as `Validated`. State records the search cluster identity and physical UUIDs of the original and replacement generations.
7. An operator can explicitly activate a validated fixture after confirming that writers are stopped, publication is drained, and integrity signals have been reviewed. Search rechecks the snapshot against the replacement, persists switch intent, then atomically changes the public read/write aliases and their generation guards and removes the temporary aliases and their generation/role guards.
8. Search observes the complete alias and guard topology after switching. The original physical index is retained; no generation is automatically deleted.

Reconstruction state is stored in `<stream>:<group>:rebuilds`; `<stream>:<group>:rebuild-owner` enforces one active reconstruction. Activation state is stored in `<stream>:<group>:activations`; `<stream>:<group>:activation-owner` serializes activation and prevents it from overlapping a reconstruction. State includes the source boundary and digest, provider, credential-free endpoint identity, actual cluster identity, physical index UUIDs, aliases, progress, phase, and outcome. It contains no engine or broker credentials. Status commands report the owner claim. Use the same broker, stream, group, provider, endpoint, and alias configuration used for the operation; mismatches are rejected rather than interpreted as the same environment.

Target names are `paperless-rebuild-<run-guid-without-hyphens>`, with `-read` and `-write` temporary aliases. Destinations must not already exist. A failed/interrupted generation is never deleted automatically. Start a retry with a new run GUID and a new isolated generation.

An orderly reconstruction failure records `Failed` and releases ownership. A process interruption can leave an owner claim. Before abandoning such a run, an operator must independently confirm that the original process is stopped and then use the explicit confirmation flag. Abandonment updates state only; it does not delete or alter engine resources. The feature intentionally does not implement leases, distributed fencing, or automatic takeover.

Activation persists `Switching` before the engine mutation. If the response is lost, the coordinator inspects the actual aliases and guards rather than repeating the mutation. If it cannot establish a complete old or replacement topology, it records `RecoveryRequired` and keeps the owner claim. Explicit recovery requires `--confirm-process-stopped` and only inspects the stored cluster/index identities and effective topology; it never replays the alias mutation. If the replacement is fully active, recovery records `Activated`; if the original topology is still observed, it remains `RecoveryRequired` until engine-side quiescence is independently confirmed because an earlier alias request may still be executing. Mixed or incompatible topology also remains blocked for operator investigation. A crash after the alias operation but before the final durable state is recoverable the same way. These confirmations and ownership checks are not distributed fencing and cannot stop arbitrary external writers or administrators. Each reconstruction can be activated only once; retrying after a confirmed terminal result requires a new reconstruction run and isolated target.

## Snapshot contract

The file is UTF-8 NDJSON with one JSON object per line:

1. Header: `{"boundary":"<nonempty-guid>","manifest":[{"Id":42,"Revision":4,"Deleted":false}]}`
2. Exactly one canonical US-024 `search.document-upsert.v1` or `search.document-delete.v1` event per manifest root. Event IDs are stable and unique; the event root ID and revision match the manifest. Deleted roots require a canonical DELETE tombstone at the manifest revision. UPSERT envelopes and payloads are passed through the existing canonical schema validation without changing event metadata.
3. Completion record: `{"completedBoundary":"<same-guid-as-header>"}`

The manifest allows at most 100,000 roots. The complete file is limited to 256 MiB and each record to 16 MiB. Duplicate JSON properties, invalid UTF-8, duplicate root/event identities, missing or mismatched completion, trailing records, digest mismatch, or any mismatch between events and manifest are rejected. Event enumeration is streamed; only the bounded manifest is held in memory. Search copies the bounded source into an exclusive, user-only, delete-on-close temporary file, verifies the digest of those exact bytes before enumeration, and consumes that immutable copy.

Calculate the digest for the supplied file with:

```sh
sha256sum docs/reconstruction/synthetic.ndjson
```

The digest detects input changes; it does **not** establish Paperless authority. The signature described under *Authoritative mode* does. `boundary` identifies the source snapshot's declared point-in-time boundary.

## Commands

Administrative invocations build the application configuration but do not start HTTP hosting or the normal indexing consumer. They use the configured Search engine credentials and the operational Valkey TLS/credentials. Production use requires TLS and broker authentication. Plain Valkey is accepted only for explicitly enabled Development loopback testing.

```sh
run_id="$(uuidgen | tr '[:upper:]' '[:lower:]' | tr -d '-')"
sha256sum docs/reconstruction/synthetic.ndjson
dotnet run --project src/SearchService.Api -- \
  --reconstruct "$run_id" "paperless-rebuild-$run_id" \
  docs/reconstruction/synthetic.ndjson <sha256>
dotnet run --project src/SearchService.Api -- --reconstruction-status "$run_id"
dotnet run --project src/SearchService.Api -- --abandon-reconstruction "$run_id" --confirm-process-stopped
dotnet run --project src/SearchService.Api -- \
  --activate-reconstruction "$run_id" docs/reconstruction/synthetic.ndjson <sha256> \
  --mode fixture --confirm-fixture-only --confirm-writers-stopped \
  --confirm-publication-drained --confirm-integrity-reviewed
dotnet run --project src/SearchService.Api -- --activation-status "$run_id"
dotnet run --project src/SearchService.Api -- \
  --recover-activation "$run_id" --confirm-process-stopped --mode fixture \
  --confirm-fixture-only --confirm-writers-stopped --confirm-publication-drained \
  --confirm-integrity-reviewed
```

Fixture activation is accepted only when `ASPNETCORE_ENVIRONMENT=Development`, the configured engine endpoint is loopback, and all four explicit flags are present. These flags are operator assertions, not evidence supplied by Paperless or proof that a producer/consumer is stopped. The CLI does not start HTTP hosting or the indexing consumer. Fixture mode cannot activate a signed snapshot, and authoritative mode cannot activate a fixture.

The same `IndexingConsumer` stream/group configuration selects the durable state keys. Restrict its broker ACL to the stream and the `attempts`, `dead`, `lost`, `replays`, `rebuild-owner`, `rebuilds`, `activation-owner`, and `activations` control keys, plus required Valkey group operations and scripting. Reconstruction and activation need engine permissions to inspect physical identities and aliases, create the isolated generation and temporary aliases/guards, index/refresh/search/count/read its documents, atomically update public aliases and remove temporary aliases/guards, and inspect health. Give these permissions only to the authorized operator identity; do not use general-purpose administrative credentials.

Valkey Lua scripts are atomic with respect to interleaving commands, but script errors do not roll back commands already executed. In particular, if replay `XADD` succeeds and recording the replay ID then fails, repeating the command can publish a duplicate. Stable event IDs and US-034 revision-aware operations make duplicate delivery safe, but operators must inspect the replay audit hash and stream after uncertain replies. Reconstruction begin/save scripts can similarly leave an owner claim or state record after an uncertain response; do not assume that a timeout means no write occurred.

## Authoritative mode

Paperless supplies the feed (`docs/search-projection.md` in paperless-ngx):

- A **publication barrier** pauses its publisher. Documents stay writable, and newer events wait in its delivery store.
- Behind the barrier, `search_projection_export` records every pre-existing document, then writes the latest event of every known root, including DELETE tombstones, from one REPEATABLE READ transaction.
- The file is **signed** with HMAC-SHA256. The key has at least 32 bytes and is shared between the Paperless operator and the Search operator.

```sh
export Reconstruction__SnapshotKeyFile=/run/secrets/search-snapshot-key
dotnet run --project src/SearchService.Api -- \
  --reconstruct "$run_id" "paperless-rebuild-$run_id" "$snapshot" "$sha256" --signature "$signature"
dotnet run --project src/SearchService.Api -- \
  --activate-reconstruction "$run_id" "$snapshot" "$sha256" \
  --mode authoritative --confirm-publication-paused --confirm-integrity-reviewed
```

Release the Paperless barrier only after the activation is observed. Every change committed after the snapshot is still pending, so it reaches the new generation. Events published before the barrier and consumed late are rejected as Stale or Duplicate. If a step **before activation** fails, release the barrier: the previous generation keeps receiving every pending event. If the activation fails or its outcome is uncertain, keep the barrier engaged. A switch that recovery cannot confirm stays `RecoveryRequired`: inspect the aliases and confirm engine quiescence manually before releasing. Recover an uncertain switch with `--recover-activation "$run_id" --confirm-process-stopped --mode authoritative --confirm-publication-paused --confirm-integrity-reviewed`, keeping the barrier engaged until it resolves.

Search cannot observe the barrier, so `--confirm-publication-paused` is an operator assertion. Releasing it before the switch loses the events published in between until Paperless records a newer revision. Review dead-lettered and lost entries before `--confirm-integrity-reviewed`; the snapshot supersedes their content.

## Limitations

Search reads a file through `FileReconstructionFeed`; there is no online feed API. The signature authenticates the producer of the file, not the moment it was made: an operator can replay an older signed snapshot. The sample file is synthetic and unsigned.

Search must not claim completeness while source gaps, missing pending entries, or unresolved integrity failures remain. Bounded stream replay is deferred: current stream IDs and retention do not prove a Paperless commit watermark.

Automatic failure cleanup, distributed fencing, and operational cutover remain out of scope. The previous physical generation is retained but is not assumed to be a safe rollback target. Do not reverse aliases after any writes may have reached the replacement. A rollback is safe only while the same publication barrier remains engaged and no event has reached the replacement. Otherwise, keep the current generation active and require a fresh reconstruction.

## Verification

From `search-service/`:

```sh
dotnet restore SearchService.slnx
dotnet build SearchService.slnx --no-restore
dotnet test SearchService.slnx --no-build --filter FullyQualifiedName~ReconstructionFeedTests
dotnet test SearchService.slnx --no-build --filter FullyQualifiedName~IndexingConsumerTests
```

Real provider scenarios use explicitly disposable loopback services. They create uniquely named Valkey keys, generations, aliases, and guard aliases, and clean up only those names:

```sh
export US037_TEST_DISPOSABLE=true
export US037_TEST_VALKEY_PORT=16379
export US037_TEST_ELASTICSEARCH=http://127.0.0.1:19200/
export US037_TEST_OPENSEARCH=http://127.0.0.1:19201/
dotnet test SearchService.slnx --no-build --filter FullyQualifiedName~ReconstructionLiveTests
dotnet test SearchService.slnx --no-build --filter FullyQualifiedName~IndexingConsumerLiveTests
dotnet test SearchService.slnx --no-build
dotnet format SearchService.slnx --verify-no-changes --no-restore
```
