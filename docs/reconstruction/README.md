# Controlled Search Index Reconstruction (US-037 Increment 3)

This increment supports reconstruction from a bounded, immutable NDJSON snapshot into an isolated v3-compatible generation. It does not publish or switch the public read/write aliases and is not an operational cutover workflow.

## Workflow and safety

1. An authorized operator supplies a run GUID, the corresponding isolated target name, a snapshot file, and its expected SHA-256 digest.
2. Search validates the snapshot header, manifest, every canonical US-024 UPSERT/DELETE event, unique event identities, the completion marker, and the digest again after the stream has been consumed.
3. Search durably claims the single reconstruction slot in Valkey, then prepares a unique generation with temporary filtered read and write aliases. The existing public aliases and their target remain in place.
4. The coordinator applies each event through the revision-aware US-034 indexing operation. Events must exactly match the manifest; stale, conflicting, invalid, or retryable results fail reconstruction.
5. Search refreshes the replacement, checks physical count and every expected root/revision/deletion marker, then verifies read-alias visibility and that public aliases did not change.
6. Only a fully consumed and validated input is recorded as `Validated`. The replacement remains isolated and is not activated.

The state record is stored in `<stream>:<group>:rebuilds`; `<stream>:<group>:rebuild-owner` enforces one active run. It includes the run ID, source boundary and verified digest, provider, a SHA-256 identity of the credential-free engine endpoint, target, public and temporary aliases, expected/processed counts, phase, and validation result. It contains no engine or broker credentials. The status command also reports whether this run currently holds the owner claim. Read status from the same broker, stream, group, provider, endpoint, and alias configuration used for the run; mismatches are rejected rather than interpreted as the same environment.

Target names are `paperless-rebuild-<run-guid-without-hyphens>`, with `-read` and `-write` temporary aliases. Destinations must not already exist. A failed/interrupted generation is never deleted automatically. Start a retry with a new run GUID and a new isolated generation.

An orderly failure records `Failed` and releases ownership. A process interruption can leave an owner claim. Before abandoning such a run, an operator must independently confirm that the original process is stopped and then use the explicit confirmation flag. Abandonment updates state only; it does not delete or alter engine resources. The feature intentionally does not implement leases, distributed fencing, or automatic takeover. If a Valkey response is uncertain, inspect the persisted run and owner before taking action.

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

The digest detects input changes; it does **not** establish Paperless authority. `boundary` identifies the source snapshot's declared point-in-time boundary and is not proof of transaction consistency or synchronization with concurrent updates.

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
```

The same `IndexingConsumer` stream/group configuration selects the durable state keys. Restrict its broker ACL to the stream and the `attempts`, `dead`, `lost`, `replays`, `rebuild-owner`, and `rebuilds` control keys, plus required Valkey group operations and scripting. Reconstruction needs engine permissions to inspect the active aliases/generations, create the isolated generation and temporary aliases/guards, index/refresh/search/count/read its documents, and inspect health. Give these permissions only to the authorized operator identity; do not use general-purpose administrative credentials.

Valkey Lua scripts are atomic with respect to interleaving commands, but script errors do not roll back commands already executed. In particular, if replay `XADD` succeeds and recording the replay ID then fails, repeating the command can publish a duplicate. Stable event IDs and US-034 revision-aware operations make duplicate delivery safe, but operators must inspect the replay audit hash and stream after uncertain replies. Reconstruction begin/save scripts can similarly leave an owner claim or state record after an uncertain response; do not assume that a timeout means no write occurred.

## US-047 feed agreement and limitations

This increment supplies only `FileReconstructionFeed` for controlled fixtures. It does not retrieve authoritative Paperless data, define a Paperless transaction/snapshot API, provide a write barrier, reconcile committed events concurrent with the snapshot, or prove that the declared boundary includes all changes. The sample file is synthetic.

Before US-047 integration, Paperless and Search must agree on an authenticated authoritative feed that provides a consistent source boundary, complete current root projections including required tombstones, stable canonical event identities/revisions, and a durable replay position or equivalent synchronization mechanism. Search must not claim completeness while source gaps, missing pending entries, or unresolved integrity failures remain.

Public alias activation, rollback, concurrent-change reconciliation, automatic failure cleanup, distributed coordination, and operational cutover are intentionally out of scope. A future activation increment must verify its source boundary/replay position, replacement completeness and query visibility, prove that all required concurrent changes are applied, atomically switch the supported aliases, and define a rollback/retention procedure before deployment.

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
