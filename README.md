# Search Service

Search Service is the foundation for the document search microservice in the **Dream Team Software Development 6 Capstone**. The project incrementally extracts search capabilities from [Paperless-ngx](https://github.com/paperless-ngx/paperless-ngx) into an independently deployable **ASP.NET Core (.NET 10)** service. Elasticsearch is the default search engine; OpenSearch can be selected through configuration.

> **Current status:** US-032 provides configurable Elasticsearch/OpenSearch connectivity, a shared HTTP transport, startup configuration validation, and engine readiness checks. US-033 provides index preparation, mapping and analyzer validation, template-alias preflight checks, and controlled alias initialization. US-034 applies canonical UPSERT/DELETE indexing operations directly. US-035 implements the candidate HTTP operation, TEXT, TITLE and the agreed ADVANCED subset, seven canonical sorts on compatible generations, and PIT/cursor traversal. US-036 adds highlights, suggestions with supporting documents, and lexical MORE_LIKE. US-037 implements the opt-in Valkey consumer, durable retry/recovery, isolated fixture reconstruction, and Development-loopback-only fixture alias activation with explicit recovery. Disposable integration tests have passed against Elasticsearch 8.19.0 and OpenSearch 2.19.7. The endpoint fails closed unless trusted service identity is installed; US-049 supplies the authentication middleware. Paperless publication, authoritative reconstruction, concurrent-change reconciliation, production cutover and Paperless ACL integration remain separate work; final document authorization belongs to Paperless.

The [US-024 Sort schema](docs/interfaces/search/search-api.v1.yaml) and US-035 require all seven sort fields in both directions. The executor supports `RELEVANCE` (default best first), `CREATED`, `NUM_NOTES`, `ARCHIVE_SERIAL_NUMBER`, `PAGE_COUNT`, `ADDED` and `MODIFIED`. Added and modified timestamps accept RFC 3339 offsets and up to six fractional digits; their UTC instants must be within years 0001–9999. Indexing rejects values outside this domain or with greater precision instead of rounding or truncating. The compatible v3 mapping stores exact signed UTC epoch microseconds in `added_epoch_micros` and `modified_epoch_micros`; v2 millisecond `date` values remain unchanged. Timestamp sorts fail closed with `CapabilityUnavailable` if the read mapping is not v3-compatible. Every order ends with the ascending numeric root ID for equal canonical values. Scores are provider-specific and are omitted from the response.

**Nullable sorts.** The [SearchDocument schema](docs/interfaces/search/search-document.v1.schema.json) requires both numeric properties and permits explicit null. Their v2 doc values (`asn`, `page_count`) are absent for null. Paperless omits the same values in `TantivyBackend._build_tantivy_doc` and uses native unsigned field sorting in `search_ids`. US-024 does not specify null placement. With the Paperless schema and Tantivy 0.26.0, the observed keys were `0, 7, 7, missing, missing` ascending and `7, 7, 0, missing, missing` descending for **both** fields. Reproduce from this directory with `PYTHONPATH=../paperless-ngx/src ../paperless-ngx/.venv/bin/python -B tools/check-nullable-sort-legacy.py`. US-035 preserves that legacy placement and applies its numeric root tie-breaker within each group. For ascending page counts, the sort reads the same doc value twice: a real maximum has keys `(Int64.MaxValue, Int64.MaxValue)`, and an absent value has `(Int64.MaxValue, -1)`. The second key sorts descending. Both keys survive continuation exactly.

**Timestamp generation compatibility and migration boundary.** The approved timestamp policy is reflected in the [SearchDocument schema](docs/interfaces/search/search-document.v1.schema.json) and implemented in the v3 mapping, which is the initializer's default generation. A v3-compatible read generation provides exact signed epoch-microsecond keys; v2 date fields preserve only milliseconds and cannot recover discarded fractions. Compatible v2 generations remain usable for indexing and queries that do not require exact timestamp keys; timestamp sorts and ADVANCED `added`/`modified` filters fail closed unless the read mapping is v3-compatible. Writes to v2 omit the v3-only derived keys. The initializer creates or validates the explicitly configured generation and can publish aliases when they do not yet exist; it does not migrate or replace existing targets. Production population, event reconciliation, rollback and PIT drain remain operator responsibilities. Authoritative activation accepts only a signed Paperless snapshot taken behind its publication barrier (`docs/reconstruction/README.md`). Fixture activation is limited to disposable Development loopback environments and must not be used as evidence of production synchronization. Do not point production aliases at an empty generation or assume initializing v3 backfills existing documents.

Each initial search verifies the single filtered read alias and opens a point in time (PIT) on it. Every PIT search explicitly excludes `search_deleted:true`, including continuations. A document deleted after the PIT opens can still appear as its original live revision. Paperless must check current permissions before display. The executor requests one extra hit to determine `hasMore`. The cursor resumes after the last **returned** hit using the complete engine sort tuple, including Elasticsearch’s implicit shard document value. The absolute one-based rank continues across pages. All pages carry the first page’s pre-authorization count and its original exact or lower-bound relation. Continuations skip recounting.

Set `CandidatePagination__Key` to a Base64-encoded 32-byte random key (generate once with `openssl rand -base64 32`). Provision it through the deployment secret store. All replicas serving the same traversal need the same dedicated key, endpoint configuration and synchronized clocks. Restart the replicas to load a replacement key. Rotation invalidates outstanding cursors. AES-256-GCM protects the PIT ID, sort values, absolute position, count, expiry and ADVANCED time reference. Authentication binds the exact query text, mode, effective sort, limit, trusted service caller, provider, endpoint and read alias. Tokens are versioned and bounded to 4096 characters. If the key is missing or malformed, caller identity is unavailable, or the state exceeds this bound, a multi-page search returns a controlled capability failure.

Each successful page with more results grants up to 120 seconds to continue. The executor uses the latest PIT ID and attempts to close it after the last page or a failed operation. The engine reclaims abandoned PITs and failed closes after lease expiry. Follow one cursor chain sequentially. An expired cursor or a missing snapshot requires a fresh traversal. Changed context or tampering produces an invalid-continuation failure. Elasticsearch uses the `_pit` API and OpenSearch uses `_search/point_in_time`. Grant engine credentials PIT open, search, and close privileges in addition to read-alias inspection. When configured stemming is enabled and a text pattern is queried, the engine account also needs the provider's analyze privilege for the read alias (`indices:admin/analyze` in Elasticsearch; the equivalent Analyze API permission in OpenSearch). The service bounds stem-input expansion and returns a controlled dependency failure if analysis is denied or malformed; it does not log the query or substitute an unstemmed pattern. All replicas in one cursor traversal must share the same pagination key. See the [Elasticsearch pagination guide](https://www.elastic.co/guide/en/elasticsearch/reference/8.19/paginate-search-results.html) and [OpenSearch PIT API](https://docs.opensearch.org/2.19/search-plugins/searching-data/point-in-time-api/).

## Candidate HTTP operation

The ACL sends `POST /api/v1/search/candidates` with `Content-Type: application/json` and one caller-generated UUID in `X-Correlation-Id`. The host echoes that UUID and returns pre-authorization candidates. `candidateCount` is the Search Service candidate total, never an authorized public count; Paperless must authorize candidates and compute any public count itself. For example, this request asks for up to two title matches.

```json
{"mode":"TITLE","queryText":"invoice","limit":2,"sort":{"field":"CREATED","direction":"DESC"}}
```

A complete one-hit response is shown below. For a partial page, repeat the request with its opaque `nextCursor` in the optional `cursor` property. To start a traversal, omit `cursor`. Preserve 64-bit IDs and ranks when decoding the response.

```json
{"hits":[{"rootDocumentId":42,"candidateRank":1}],"candidateCount":{"value":1,"relation":"EXACT"},"hasMore":false,"nextCursor":null}
```

**Service identity.** The default host returns 401. US-049 supplies optional middleware that authenticates the service, authorizes the candidates operation and installs the server-side `CandidateServiceCaller` feature with a stable service ID and permission decision. US-045 must present the corresponding service credential. Request headers and correlation IDs cannot establish that identity. A trusted deadline can bound the request. For ADVANCED date expressions, supply the Paperless query timezone through the trusted feature. The original temporal context is retained across continuation. Configure the filtered `SearchIndex:ReadAlias` for execution and the pagination key described above for multi-page results.

### Provision Search identities

The `tools/search_iam_provision.py` tool provisions two independent confidential
clients in an **existing** Keycloak realm. It requires Python 3, an HTTPS URL
whose hostname resolves from the machine running the command, a trusted CA, an
existing Keycloak administrator, and three private files containing the admin
password and two distinct Search client secrets. Generate the secrets privately
and never commit them. The tool refuses conflicting existing clients or scopes;
it does not change OCR identities. Newly created clients have inherited default
and optional scopes removed before their Search-specific scope is assigned.

```sh
python tools/search_iam_provision.py \
  --keycloak-url https://keycloak.example:18443 --realm ocr-svc6 \
  --ca-file /private/keycloak-ca.pem --admin-user ADMIN_NAME \
  --admin-password-file /private/admin-password \
  --django-secret-file /private/django-search-secret \
  --acl-secret-file /private/acl-search-secret
```

The command can be run again with the same secrets. If an interrupted operation
leaves a conflicting client, inspect it in Keycloak before changing it; the tool
does not overwrite existing security settings. The identities are
`paperless-django-search` (audience `paperless-search-acl`, scope `search.request`)
and `paperless-acl-search` (audience `search-service`, scope `search.query`).
This provisions authentication only; it does not enable Search delegation or
replace Paperless document authorization. Run the tool's local tests with
`python -m unittest tools/test_search_iam_provision.py`.

**Errors.** Every operation error includes `code`, a safe `message`, `retryable` and `correlationId`. The server generates a diagnostic UUID when the incoming correlation header is missing or invalid. The HTTP body budget is 128 KiB. Malformed JSON, incompatible request shapes, invalid modes, dates, numbers, excessive query length and invalid cursors return the US-024 400 codes. ADVANCED parser errors can include field-level `details`. A well-formed expression outside the translated subset or a blocked sort returns 400 `INVALID_QUERY`. Phrase, field-specific pattern and nested-metadata support depends on the configured mapping/analyzer; exact timestamp sorts and `added`/`modified` ADVANCED filters require a v3-compatible read generation. Missing operational capabilities return 503 `SERVICE_UNAVAILABLE` with `retryable:false`. A missing temporal context also makes date queries unavailable.

An unauthenticated service receives 401 and a forbidden service receives 403. An expired cursor returns 410. Overload, transient dependency failure and deadline expiry return 429, 503 and 504 respectively with advisory retryability. Unexpected failures return 500 `INTERNAL_ERROR`. See the [canonical codes and response schemas](docs/interfaces/search/search-api.v1.yaml). Each disposable provider test also sends a TITLE request through the real ASP.NET Core route using a test-installed trusted caller.

## Highlights, suggestions and similar documents

All operations use the same service identity, `X-Correlation-Id` header, deadline and error body as candidates, and follow the [canonical contract](docs/interfaces/search/search-api.v1.yaml). Every ID, fragment and term is an untrusted candidate: Paperless must check current permissions and content before showing it. Request and response examples are in [docs/interfaces/search/examples/](docs/interfaces/search/examples/).

| Operation | Returns | Request errors |
| --- | --- | --- |
| `POST /api/v1/search/highlights` | For 1–100 requested roots, in request order, those that still match, with `content` and `notes` fragments. | 400 `INVALID_MODE`, `INVALID_QUERY`, `QUERY_TOO_LONG`, `INVALID_DATE`, `INVALID_NUMBER` |
| `POST /api/v1/search/suggestions` | Words starting with `prefix` in the roots the `viewer` may see, most frequent first, from one snapshot. | 400 `INVALID_QUERY` (prefix, limit, shape), `INVALID_CURSOR` (tokens); 410 `CURSOR_EXPIRED` |
| `POST /api/v1/search/suggestions/supporting-documents` | Every root visible to the session viewer that contains one suggested term in that snapshot, in ascending ID order. | Same as suggestions |
| `POST /api/v1/search/candidates` with `mode: MORE_LIKE` | Lexically similar roots, best first, without the seed. | Candidate errors; 410 `CURSOR_EXPIRED` |

Dependency failures return the candidate codes (429, 503, 504, 500).

### Highlights

Fragments are HTML-escaped text with matches in `<em>`, at most one fragment of about 150 characters per field. A matching root with nothing to mark has `"highlights": {}`; a root that is missing, deleted or no longer matches is omitted.

| Mode | `content` marks | `notes` marks |
| --- | --- | --- |
| `TEXT` | Each whitespace-separated word (`+` and `-` separate words) | Nothing |
| `TITLE` | Nothing | Nothing |
| `ADVANCED` | Unfielded and `content:` words and phrases | Every word and phrase, whatever its field |

Excluded (`NOT`) words are never marked. Only the first 1,000,000 characters of a field are analyzed for highlighting; later text still matches but is not marked. A fragment never carries a run of 500 or more characters without a space: it is cut there, keeping the first marked piece, so that its text stays contiguous in the document (Paperless checks this before showing it); a longer run of spaces becomes one space. When such a run makes the engine response exceed `SearchEngine__MaxResponseBytes`, the request is repeated over halves of the requested roots and the root responsible is returned with `"highlights": {}`.

### Suggestions

1. Send `prefix`, `limit` and `viewer`. Keep `sessionToken`, each `termToken` and `nextCursor`.
2. While `hasMore` is true and more terms are needed, repeat `prefix`, `limit` and `viewer` with the latest `sessionToken` and `cursor`.
3. For each term to verify, call supporting documents with `sessionToken`, `termToken` and `limit`; follow its `nextCursor`.

```json
{"prefix": "invo", "limit": 10, "viewer": {"userId": 7, "groupIds": [2]}}
```

```json
{"sessionToken": "...", "expiresAt": "2030-01-01T12:05:00Z",
 "suggestions": [{"term": "invoice", "termToken": "...", "documentCount": 3}],
 "hasMore": false, "nextCursor": null}
```

**Viewer.** `viewer` is required and is exactly `{"unrestricted": true}` or `{"userId": 7, "groupIds": [2]}` (positive IDs, at most 1,000 groups, `groupIds` may be empty). Terms, `documentCount`, order and supporting documents come only from the roots that viewer may see: roots without an owner, owned by the user, or on which the user or one of the groups is a viewer. An unrestricted viewer sees every root. The viewer travels inside `sessionToken`, so supporting documents does not repeat it; a continuation with another viewer is `INVALID_CURSOR`. Suggestion session tokens are limited to 32,768 characters. Term tokens and cursors remain limited to 4,096. Large engine PIT identifiers can still exceed the session budget and return 503.

**Permission fields.** The rule is read from three optional [SearchDocument](docs/interfaces/search/search-document.v1.schema.json) fields, sent together or not at all: `ownerId` (a user ID or null), `viewerUserIds` and `viewerGroupIds`. A root indexed without them has unknown visibility and never contributes to a restricted viewer. They are stored as `visibility_keys`, not as sent. A permission or grant change reaches suggestions only when the producer republishes the root with a higher revision (the same revision with other content is a conflict). Indexed permissions can lag, so Paperless still checks current permissions before showing a term.

**Order and limits.** Terms are ordered by `documentCount` descending, then term ascending. A traversal ranks at most the 10,000 most frequent matching terms, and each page ranks again from the top. Successful ranked pages require one participating shard and exact aggregation metadata. More shards, an uncontinuable ranking at the cap, or a rotated PIT identifier cause a controlled failure. Consumers can use the next exact indexed count as an upper bound on all remaining authorized counts over this snapshot.

**Session lifetime.** A session lasts 30 seconds from its first page and is not extended: finish both traversals before `expiresAt`, or start again. Tokens are encrypted with `CandidatePagination__Key` and bound to the service caller, session, request and engine configuration. Without the key these operations return 503.

Words come from title, effective content, correspondent, document type and tags. They are lowercased and ASCII-folded, split on anything that is not a letter or digit, and limited to 128 UTF-8 bytes. The prefix is trimmed and folded the same way; one containing a space or punctuation matches nothing.

**Index requirement.** Suggestions need the `autocomplete_word` and `visibility_keys` fields, written at indexing time into generations created by this version. An earlier generation, with or without words, stays valid for indexing, activation and every other query, but suggestions return 503 `SERVICE_UNAVAILABLE` (`retryable: false`) for every viewer. Nothing is backfilled: populate a new generation from authoritative events. Upgrade indexing consumers before producers send permission fields: an older consumer rejects them as invalid, and writes documents without keys into a new generation.

**Engine limits.** Each session with results holds a point in time for up to 30 seconds after its last read (a candidate traversal: 120 seconds). OpenSearch allows 300 open PIT contexts by default (`search.max_open_pit_context`), shared with candidate search, so about 10 suggestion requests per second sustained can exhaust it. Debounce keystrokes on the client or raise the limit.

### MORE_LIKE

The engine picks up to 12 terms from the seed's title, effective content, correspondent, document type, storage path, original filename and tags (term and document frequency 1, any term may match). This is lexical similarity, not semantic or vector search. An unknown or deleted seed returns an empty page; Paperless must authorize the seed before calling.

Continuation works like other candidate cursors, bound to the seed and limit. Because the engine reads seed terms live, any change to the seed between pages ends the traversal with 410 `CURSOR_EXPIRED`. The engine account also needs permission to read single documents and term vectors on the read alias.

### Differences from legacy Paperless

| Area | Legacy (Tantivy) | Search Service |
| --- | --- | --- |
| Highlight markup | `<b>` | `<em>`, as in the contract example |
| Fragment selection | 150-character snippet | Engine's unified highlighter: sentence-aware, so text and length can differ |
| Phrase markup | Per term | Elasticsearch may mark a phrase as one span; OpenSearch marks each word |
| Note fragment | One snippet over all notes joined | Best fragment of the individual notes |
| Large documents | Whole text analyzed | First 1,000,000 characters analyzed |
| Suggestion order and limit | Document frequency, then alphabetical; public limit | Same order over indexed visibility; at most 10,000 ranked terms; Paperless verifies and applies the public limit |
| Suggestion visibility | Filtered by indexed grants | Filtered by indexed grants for the given viewer; Paperless still checks supporting roots |
| Suggestion words | Any length | Up to 128 UTF-8 bytes; words in scripts with combining marks may split differently, and Paperless then drops them |
| Similarity terms | Taken from the whole stored document | Only the text fields listed above; not notes or custom fields |
| Similarity ranking | Tantivy scoring; deleted-statistics panic returns nothing | Engine BM25; no scores returned |

## Search engine connection

### Service authentication (in progress)

Search can validate a Keycloak JWT when `SearchAuthentication__Enabled=true`. Configure
`SearchAuthentication__Authority` with the exact HTTPS issuer, and set `Audience`, `Scope`,
and `ClientId` under the same prefix to the approved Search values.
`SearchAuthentication__QueryTimeZone` sets the IANA time zone used to resolve relative
dates in `ADVANCED` queries (for example `created:today`). It defaults to `UTC`; set it
to the same value as `PAPERLESS_TIME_ZONE`. An unknown zone stops startup. The client must be
restricted in Keycloak to the intended ACL machine identity. The endpoint rejects calls
when no trusted identity is installed; disabling this configuration does not make it public.
The ACL host integration, provisioning, and verification against Keycloak remain incomplete.

The `SearchEngine` configuration section selects one engine per service instance. The HTTP transport is shared by future indexing and query adapters; it does not create or delete indices.

The local Elasticsearch and OpenSearch images install the ICU analysis plugin for Unicode normalization. Every engine node used for index preparation must have the matching `analysis-icu` plugin installed. Index generation preparation creates a new empty index or validates an existing one; it does not populate documents or switch aliases.

The index accepts the proposed canonical SearchDocument field names and retains the original snapshot in `_source`. Canonical numeric and text fields also populate the legacy-compatible physical fields used for lookup and numeric ordering. Null, empty, and missing values remain distinct in `_source`; engine `exists` queries alone do not distinguish all of them. The SearchDocument schema and query integration are still proposals, and future indexing and query adapters must honor the physical mapping. Schema, analyzer, and language versions are recorded in mapping metadata. Use a new index generation when these definitions change. A future vector mapping can be added in a new generation; lexical search does not require embeddings.

To initialize OpenSearch locally, first start its image, then run the initializer without the Elasticsearch dependency:

```sh
docker compose -f compose.search-engines.yaml --profile opensearch up -d --build opensearch
docker compose -f compose.search-engines.yaml --profile index-init run --rm --no-deps -e SearchEngine__Provider=OpenSearch -e SearchEngine__Endpoint=http://opensearch:9200 search-index-init
```

Wait for OpenSearch to accept requests before running the initializer. To prepare a separate generation without publishing or moving aliases, set `SearchIndex__Name` to the new name and run the application with `--prepare-search-index`. `--initialize-search-index` creates or validates the configured index and publishes aliases. Neither command populates a new generation or switches existing aliases.

Before creating a generation or either hidden role index, the initializer calls `POST /_index_template/_simulate_index/{index}` and reads `GET /_template`, `GET /_index_template`, and `GET /_component_template`. Elasticsearch 8.19 and OpenSearch 2.19 simulate composable templates and their components. Their simulation returns an empty object when no composable template matches, even when legacy templates may match. The initializer therefore checks legacy templates separately and conservatively inspects every matching composable template and its referenced components. Any alias in a matching template is rejected, including aliases in lower-priority templates or templates that may not apply to a hidden index. Existing indices are validated without this preflight.

The initialization role needs cluster privileges to simulate and read index and component templates as well as its existing index, health and alias permissions. Elasticsearch 8.19 requires `manage_index_templates` for simulation, which also permits template changes, so protect the initializer credentials and restrict their use. OpenSearch Security requires the corresponding simulation and read actions, including `indices:admin/index_template/simulate_index`, `indices:admin/index_template/get`, `indices:admin/template/get`, and `cluster:admin/component_template/get`; verify the effective role against the deployment. Denied access, unavailable APIs, invalid responses, missing referenced components and response-size limits stop creation. To diagnose a rejection, an authorized operator can run the four requests above for the exact index name and inspect matching patterns, component references and alias definitions. Check the legacy templates even when simulation is empty. Inspect `GET /_alias/{alias}` and `GET /{index}` for any existing target before retrying. Resolve the template conflict or permissions through the cluster's normal change process, then rerun the same bootstrap command. The initializer never edits templates or deletes a generation.

Simulation and template inspection are separate requests from index creation. A concurrent template change can therefore attach an alias after the checks. A supported deployment must dedicate a controlled namespace for generation names and both `.paperless-search-role-*` indices, restrict changes to all matching legacy, composable and component templates, and coordinate those changes outside bootstrap. The operator must keep the applicable definitions stable from preflight through creation. A shared cluster whose administrators can independently change matching templates during bootstrap is unsupported until this control is established.
### Applying indexing operations

`IIndexingOperation` accepts a canonical UPSERT or DELETE envelope and returns `Applied`, `Duplicate`, `Stale`, `Invalid`, `Conflict`, `RetryableFailure`, `TerminalFailure`, or `IncompatibleDestination`. It validates the embedded contract schemas and cross-field invariants before contacting the engine. The configured write alias stores one record per root ID; optimistic concurrency ensures that simultaneous operations cannot overwrite a newer revision. An identical redelivery includes the same event ID and full envelope content. A different event or content at the same revision is a conflict. Network timeouts and HTTP 408, 429, or 5xx responses are retryable; other engine errors are terminal. An uncertain acknowledgement is safe to retry with the same event.

Deletes persist a marker and its revision in the index, rather than physically deleting the record. The read alias filters these markers from searches and counts; callers must search through that alias. Engine document GET APIs and direct access to physical indices do not enforce this search filter and are not public read interfaces. An acknowledged write is not necessarily searchable immediately; tests explicitly refresh before asserting visibility.

Before reading or writing a document, the operation validates that the configured write alias has a single write target with a compatible v2 or v3 definition. A missing or incompatible target returns `IncompatibleDestination` without writing. An unavailable engine returns a retryable failure. Fresh installations default to v3; existing compatible v2 generations remain supported for indexing, but do not contain the exact timestamp sort keys. Initialization does not migrate documents or preserve markers across generations. The operation checks the target again before writing, but an alias can change after that check. Operators must pause and drain all indexing operations before moving the write alias and preserve revision and deletion-marker state throughout cutover.

Schema version 3 adds exact epoch-microsecond timestamp keys while retaining the v2 marker fields and filtered read alias. The default physical index is `paperless-search-v3-000001`. Existing v1/v2 indices and their aliases are not migrated automatically: prepare a separate generation and preserve deletion markers during any future rebuild or cutover. Removing those markers or switching to an unpopulated generation can allow an old event to recreate a deleted document. Before moving the write alias, pause writes or use a verified cutover protocol that coordinates all in-flight operations; sequence numbers are specific to each physical index. Population, reconciliation, and cutover are subsequent work.

Initialization publishes the read and write aliases together with internal guard aliases in one engine alias update. Guards bind each public alias to both its generation and its read or write role. Two hidden internal role indices store these guards; initialization needs permission to create them and manage their aliases. Each guard has a single write index, so competing initializers that share an alias cannot publish different generations or reverse alias roles. If the initializer is interrupted before or after publication, rerun it with the same index and aliases: it checks the existing state before completing. Initializers do not delete or replace existing indices. Direct alias changes outside this initializer do not participate in this protection. Future generation switching must move the generation guard aliases in the same atomic update while retaining the role guards; this is outside US-033.

For local development on one Docker daemon, initialize Elasticsearch with:

```powershell
docker compose -f compose.search-engines.yaml --profile elasticsearch --profile index-init up -d --build search-index-init
$indexExitCode = docker wait paperless-search-index-initializer
docker logs paperless-search-index-initializer
if ($indexExitCode -ne "0") { throw "Search index initialization failed (exit code $indexExitCode)." }
```

On Linux and macOS with Docker Compose, run the same initializer with:

```sh
docker compose -f compose.search-engines.yaml --profile elasticsearch --profile index-init up -d --build search-index-init || exit 1
index_exit_code=$(docker wait paperless-search-index-initializer) || exit 1
docker logs paperless-search-index-initializer
[ "$index_exit_code" = "0" ] || exit 1
```

The initializer exits after completion. Its fixed container name prevents another container with that same name from running on the same Docker daemon. The engine coordinates alias publication across Docker daemons using the same cluster. Direct engine operations can bypass this protection. An exit code of `0` indicates successful initialization. Set `SEARCH_INDEX_NAME`, `SEARCH_READ_ALIAS`, and `SEARCH_WRITE_ALIAS` to override the default names. Set `SearchIndex__Language` to the language configured in Paperless before starting Compose (for example, `es` or `en`); if omitted, stemming is disabled, which differs from a default Paperless installation that derives English from its OCR language. Check Paperless `PAPERLESS_SEARCH_LANGUAGE` and `PAPERLESS_OCR_LANGUAGE` and configure the equivalent language explicitly. Unsupported languages, including Greek and Tamil, fail explicitly. Changing the language requires a new index generation; an existing generation with different settings is rejected.

| Environment variable | Meaning |
| --- | --- |
| `SearchEngine__Provider` | `Elasticsearch` (default) or `OpenSearch`. |
| `SearchEngine__Endpoint` | Required absolute HTTP(S) endpoint; no credentials, query or fragment in the URL. |
| `SearchEngine__Username` / `SearchEngine__Password` | Optional Basic authentication pair; inject both through a secret provider or environment. |
| `SearchEngine__ApiKey` | Alternative API key; cannot be combined with Basic credentials. |
| `SearchEngine__TimeoutSeconds` | Request deadline, 1–300 seconds; default 10. |
| `SearchEngine__MaxResponseBytes` | Maximum buffered response, 1–16,777,216 bytes; default 1 MiB. |

Outside the `Development` environment, HTTPS and credentials are required. Credentials always require HTTPS, including in development. TLS uses the operating system trust store; install the engine CA in the runtime trust store before starting the service. Never disable certificate validation or commit credentials. Requests cannot be redirected to a different origin; unsuccessful response bodies are discarded to avoid leaking engine diagnostics. The caller owns and must dispose the returned response.

`GET /health` and `GET /health/live` check that the process is running. `GET /health/ready` checks the configured engine and responds with 503 when the engine is unavailable, returns an error, times out, or does not match the selected provider. A healthy engine is not proof that an index exists or is ready.

The host validates the effective settings before serving requests. A missing section, missing endpoint, unsupported provider, or invalid credential configuration prevents startup. When the endpoint and security settings are valid, omitting `Provider` selects Elasticsearch. Startup validation does not contact the engine. A temporary outage affects readiness while the configured host continues serving liveness.

### Local development (PowerShell)

The compose file uses temporary, unauthenticated engines bound to localhost for development only. Never use this configuration in production. Docker downloads the engine images on first use.

```powershell
docker compose -f compose.search-engines.yaml --profile elasticsearch --profile api up -d --build
curl.exe http://localhost:18082/health/live
curl.exe http://localhost:18082/health/ready
```

For OpenSearch, set these variables before starting the `opensearch` and `api` profiles:

```powershell
$env:SEARCH_PROVIDER = 'OpenSearch'
$env:SEARCH_ENDPOINT = 'http://opensearch:9200'
docker compose -f compose.search-engines.yaml --profile opensearch --profile api up -d --build
```

Allow time for the engine to initialize; readiness returns 503 until it is available. To run the real-engine tests against the host ports while both engine profiles are running:

```powershell
$env:SEARCH_TEST_ELASTICSEARCH = 'http://127.0.0.1:19200/'
$env:SEARCH_TEST_OPENSEARCH = 'http://127.0.0.1:19201/'
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~SearchEngineLiveIntegrationTests
```

To exercise the shared canonical projection scenarios against both engines with the ICU plugin, run:

```powershell
$env:US033_TEST_ELASTICSEARCH = 'http://127.0.0.1:19200/'
$env:US033_TEST_OPENSEARCH = 'http://127.0.0.1:19201/'
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~SearchIndexProviderCompatibilityTests
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~SearchIndexLiveTests
$env:US033_TEST_ELASTICSEARCH = $env:US033_TEST_OPENSEARCH
$env:US033_TEST_PROVIDER = 'OpenSearch'
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~SearchIndexLiveTests
Remove-Item Env:US033_TEST_ELASTICSEARCH, Env:US033_TEST_OPENSEARCH, Env:US033_TEST_PROVIDER
```

These tests use temporary index names and clean them up. The analyzer fixtures compare representative behavior with Paperless, not every possible language or token. Unset variables cause the corresponding live tests to be reported as skipped. These local tests do not establish production TLS or authentication readiness.

For US-034 indexing operations against both engines:

```powershell
$env:US034_TEST_ELASTICSEARCH = 'http://127.0.0.1:19200/'
$env:US034_TEST_OPENSEARCH = 'http://127.0.0.1:19201/'
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~Indexing
Remove-Item Env:US034_TEST_ELASTICSEARCH, Env:US034_TEST_OPENSEARCH
```

### Candidate execution integration tests (Bash)

The opt-in `CandidateSearchLiveIntegrationTests` exercise US-034 indexing and the US-035 candidate executor against Elasticsearch 8.19.0 and OpenSearch 2.19.7. Use only disposable local engines: initialization creates unique compatible v3 indices and aliases, and may create the shared hidden role indices used by US-033. Each test deletes its own generation and role-guard aliases, but leaves the shared role indices intact. The tests require an explicit disposable-engine confirmation and loopback HTTP endpoints.

```bash
# With both disposable engines already running:
curl -fsS http://127.0.0.1:19200/
curl -fsS http://127.0.0.1:19201/
export US035_TEST_DISPOSABLE=true
export US035_TEST_ELASTICSEARCH=http://127.0.0.1:19200/
export US035_TEST_OPENSEARCH=http://127.0.0.1:19201/
dotnet test SearchService.slnx -c Release --filter 'FullyQualifiedName~CandidateSearchLiveIntegrationTests'
unset US035_TEST_DISPOSABLE US035_TEST_ELASTICSEARCH US035_TEST_OPENSEARCH
```

Wait for both engines to respond before running the tests and check the results for skipped tests. The suite covers TEXT, TITLE and representative ADVANCED boolean, phrase, metadata, CJK, timestamp and English stemming-pattern queries through the configured filtered read alias, including deletion, stale updates and restoration. It also traverses timestamp-filtered results with RELEVANCE/CREATED sorts, checks tombstone visibility, exercises snapshot eviction and verifies absolute ranks. Run `bash tools/verify-us035.sh` for a single Release build, focused and full tests, format and whitespace checks, counts and detailed local logs. With disposable verification enabled both provider tests must pass.

`SearchEnhancementLiveTests` uses the same three variables. It covers highlights (including a document far larger than the default `SearchEngine:MaxResponseBytes`), suggestion and supporting-document traversal, each visibility rule for restricted viewers, MORE_LIKE, and generations without autocomplete words or visibility keys:

```bash
dotnet test SearchService.slnx -c Release --filter 'FullyQualifiedName~SearchEnhancementLiveTests'
```

### Verify secure connectivity (PowerShell)

Use an authorized test engine with Basic authentication enforced on `GET /`, a certificate valid for the endpoint hostname, and a chain already trusted by the test process. Use a dedicated test account permitted to read engine identity and to attempt one incorrect password. The development Compose profiles use plaintext HTTP. In a fresh PowerShell session, select the provider and supply the test credentials at the prompt:

```powershell
$env:SEARCH_TEST_SECURE_PROVIDER = 'Elasticsearch'  # Use OpenSearch for an OpenSearch test engine.
$env:SEARCH_TEST_SECURE_ENDPOINT = Read-Host 'HTTPS URL of the test engine'
$credential = Get-Credential
try {
    $env:SEARCH_TEST_SECURE_USERNAME = $credential.UserName
    $env:SEARCH_TEST_SECURE_PASSWORD = $credential.GetNetworkCredential().Password
    dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~Trusted_tls_engine_accepts_valid_credentials_and_rejects_invalid_credentials
} finally {
    Remove-Item Env:SEARCH_TEST_SECURE_USERNAME, Env:SEARCH_TEST_SECURE_PASSWORD, Env:SEARCH_TEST_SECURE_PROVIDER, Env:SEARCH_TEST_SECURE_ENDPOINT -ErrorAction SilentlyContinue
    Remove-Variable credential
}
```

The test starts a Production host for each credential pair and checks readiness against the same engine. It expects HTTP 200 with the supplied password and 503 with a generated incorrect password. An unset endpoint skips the test. To verify the other TLS and configuration cases independently, run:

```powershell
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~Readiness_rejects_an_untrusted_tls_certificate
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~Production_rejects_unsecured_or_unauthenticated_connections
```

The first test requires permission to listen on loopback. It serves an ephemeral self-signed certificate and expects readiness 503 with zero HTTP requests reaching the handler. The second runs the Production options validator in memory and checks rejection of plaintext HTTP.

## Architecture

The project follows a lightweight Clean Architecture approach with explicit dependencies:

- **SearchService.Api:** ASP.NET Core HTTP entry point, contract serialization components, application startup, health checks, and dependency injection composition root. The four query routes validate US-024 JSON and map application results to HTTP through one shared pipeline.
- **SearchService.Application:** Canonical candidate request validation, candidate orchestration, provider-independent TEXT/TITLE query compilation, ADVANCED parsing and typed query models, and application abstractions.
- **SearchService.Domain:** Domain responsibility boundary, independent of external frameworks.
- **SearchService.Infrastructure:** Configurable Elasticsearch/OpenSearch connectivity, shared HTTP transport, engine readiness, US-033 index management, TEXT/TITLE and agreed-subset ADVANCED Query DSL translation, and an internal HTTP query adapter. The internal executor performs real-index candidate traversal. The opt-in Valkey indexing consumer, controlled reconstruction, Development-loopback-only fixture activation, and authoritative activation/recovery of signed Paperless snapshots are implemented; automated operational cutover and rollback remain pending.

### Project Dependencies Summary

- **SearchService.Api:** depends on SearchService.Application and SearchService.Infrastructure.
- **SearchService.Application:** depends on SearchService.Domain.
- **SearchService.Domain:** has no project references.
- **SearchService.Infrastructure:** depends on SearchService.Application and SearchService.Domain.

The API references Application and Infrastructure; Application references Domain; Infrastructure references Application and Domain. Domain has no project references. Some directories are deliberately empty and are retained using `.gitkeep` files; they reserve responsibility boundaries rather than providing functionality.

### Integration boundaries (ADR US-011)

**Paperless-ngx remains authoritative** for documents, OCR-derived content, metadata, users, groups, and final document authorization. The Search Service will own search-specific indexing and query execution, but it will **not** access Paperless's database directly or decide final document permissions.

Planned integration paths:

1. **Queries:** Paperless API → Search Anti-Corruption Layer (ACL) → Search Service via synchronous REST → selected search engine. Search returns document candidates; Paperless applies final permission filtering and returns documents.
2. **Index updates:** Paperless projects document changes into a Search-specific representation and propagates UPSERT/DELETE asynchronously to Search Service, which updates its index.

The canonical Search interface drafts and examples are maintained under [docs/interfaces/search/](docs/interfaces/search/). They define the intended service boundaries, while the end-to-end query and indexing paths remain unintegrated.

US-032 establishes the engine connectivity foundation. US-033 supplies mappings, analyzers, and index lifecycle management. US-035 supplies candidate models, validation, query compilation and parsing, partial translation, and an internal HTTP adapter. The internal candidate executor integrates these components.

The Search worker consumes synthetic canonical events from Valkey Streams. End-to-end synchronization with committed Paperless updates requires the US-047 producer.

## Repository structure

```text
search-service/
├── .editorconfig
├── .dockerignore
├── .gitignore
├── .gitlab-ci.yml
├── Directory.Build.props
├── Directory.Packages.props
├── global.json
├── SearchService.slnx
├── Dockerfile
├── README.md
├── docs/interfaces/search/  # Proposed Search contracts and examples
├── src/
│   ├── SearchService.Api/
│   │   ├── Controllers/
│   │   ├── Extensions/
│   │   ├── Properties/launchSettings.json
│   │   ├── Program.cs
│   │   ├── appsettings.json
│   │   └── appsettings.Development.json
│   ├── SearchService.Application/
│   │   ├── Abstractions/
│   │   ├── Search/
│   │   └── Indexing/
│   ├── SearchService.Domain/
│   │   ├── Models/
│   │   └── ValueObjects/
│   └── SearchService.Infrastructure/
│       ├── SearchEngine/
│       ├── Messaging/
│       └── DependencyInjection/
└── tests/
    └── SearchService.Api.Tests/
        ├── Contracts/
        └── HealthEndpointTests.cs
```

Each project under `src/` and `tests/` has its own `.csproj`. The solution includes **four production projects and one test project**.

## Prerequisites

- **.NET 10 SDK** (see `global.json` for the SDK selection policy).
- **Docker** to build and run the container.
- Git for repository workflows.

Local startup and liveness require valid configuration. Successful readiness and the opt-in provider tests also require a reachable engine.

Verify the SDK:

```bash
dotnet --version
dotnet --list-sdks
```

## Run locally

From the repository root:

```bash
dotnet restore SearchService.slnx
dotnet build SearchService.slnx -c Release --no-restore
dotnet run --project src/SearchService.Api --launch-profile http
```

The `http` development launch profile listens at `http://localhost:8080`.

From a second terminal:

```bash
curl -i http://localhost:8080/health
```

Expected result: HTTP **200 OK**, with the plain-text body `Healthy`. A request to `/` may return **404 Not Found** because no root endpoint is defined.

## Unified disposable development dependencies

Use the small helper to start local infrastructure without starting the Search API worker:

```bash
tools/start-search-dev.sh elasticsearch
tools/start-search-dev.sh opensearch
tools/start-search-dev.sh both
```

Elasticsearch listens at `127.0.0.1:19200`, OpenSearch at `127.0.0.1:19201`, and Valkey at `127.0.0.1:16379`. The helper verifies provider identity, expected engine versions and Valkey protocol readiness before reporting success. Existing services are reused without resetting data or recreating containers. The existing standalone container `search-us037-valkey` and its volume are preserved. Data is not automatically migrated into the project-prefixed Compose volume. Existing containers may retain their previous restart and healthcheck configuration.

Valkey uses a persistent named volume, AOF, `appendfsync everysec`, and `noeviction`. Every-second AOF fsync limits but does not eliminate broker-loss risk. Elasticsearch and OpenSearch use the existing ICU Dockerfiles. Engines and persistent Valkey use `unless-stopped`; the index initializer remains one-shot and has no restart policy. The containerized API keeps `IndexingConsumer__Enabled=false`; consumer development and live tests run from the host against the loopback broker, where insecure unauthenticated broker access is explicitly permitted only in Development.

For both-provider final verification:

```bash
tools/verify-us037.sh
```

The verification script restores and builds Release, runs focused and required live US-037 scenarios, provider regressions for US-032 through US-035, the default full regression suite, formatting and Git whitespace checks. Provider-specific environment variables are isolated between test groups. Test results are validated using individual TRX outcomes and reported as passed, failed, skipped and other outcomes.

Required live scenarios must execute without skips. The default regression suite intentionally permits optional integration tests to be skipped because the required live scenarios are executed separately. Trusted-TLS verification requires a separate authorized HTTPS environment and is intentionally excluded from the default disposable verification.

Each execution stores logs, summaries and TRX files in a unique directory. Missing dependencies, invalid test reports, failed tests or unexpectedly skipped required tests produce a nonzero exit code.

## Run with Docker

Build from the repository root:

```bash
docker build -t search-service:dev .
```

Run the image using host port **8082** and container port **8080**:

```bash
docker run -d --name search-service -p 8082:8080 -e ASPNETCORE_ENVIRONMENT=Development -e SearchEngine__Endpoint=http://host.docker.internal:19200 search-service:dev
docker ps --filter name=search-service
docker logs search-service
curl -i http://localhost:8082/health
```

Expected health response: HTTP **200 OK**, body `Healthy`.

Stop and remove the container:

```bash
docker stop search-service
docker rm search-service
```

The Dockerfile uses an SDK build stage and a smaller ASP.NET Core runtime stage. The final container runs as the non-root `app` user.

## Configuration

ASP.NET Core loads the standard `appsettings.json` and environment-specific configuration (for example, `appsettings.Development.json`). Environment variables can override settings.

| Setting                      | Purpose                              | Example                     |
| ---------------------------- | ------------------------------------ | --------------------------- |
| `ASPNETCORE_ENVIRONMENT`     | Runtime environment                  | `Development`, `Production` |
| `ASPNETCORE_HTTP_PORTS`      | HTTP listening port (used in Docker) | `8080`                      |
| `Logging__LogLevel__Default` | Override the default log level       | `Information`               |

The development launch profile configures `ASPNETCORE_ENVIRONMENT=Development` and `http://localhost:8080`. Development settings supply `http://localhost:9200` for the engine. The Docker image defaults to Production and port 8080. Supply an HTTPS engine endpoint and credentials when running in Production.

## Health endpoint

| Method | Path | Healthy response | Dependency |
| --- | --- | --- | --- |
| GET | `/health`, `/health/live` | 200 Healthy | Process only |
| GET | `/health/ready` | 200 Healthy | Selected engine connectivity and identity |

Readiness does not verify that an index has been initialized.

## Tests and quality checks

The solution uses xUnit and ASP.NET Core integration testing to verify application startup, configuration validation, liveness, readiness, and Search Engine behavior.

US-035 includes canonical request/response validation, candidate orchestration, TEXT/TITLE and ADVANCED translation tests, all seven sort fields, and encrypted PIT continuation. Optional live tests are available for both supported providers.

The simple-search compatibility fixture contains six synthetic document projections and 19 query cases. The pinned legacy verification tool checks their expected membership against Paperless's reference Tantivy implementation. The simple and advanced fixture suites have also been run against the pinned Paperless parser/emitter oracle. Disposable candidate integration fixtures exercise representative TEXT, TITLE and ADVANCED membership on Elasticsearch 8.19 and OpenSearch 2.19; these results do not establish exhaustive legacy equivalence.

Search Engine live integration tests are opt-in and require configured test endpoints. Local readiness tests have been verified against Elasticsearch 8.19.0 and OpenSearch 2.19.7. The trusted-TLS test using valid and invalid credentials requires a separate authorized HTTPS test engine and must not be considered passed unless executed.

Unit and component tests do not require operational search indices. Live integration tests may report skips when their endpoints are not configured; skipped tests are not evidence of successful provider verification.

See [docs/legacy/query-compatibility.md](docs/legacy/query-compatibility.md) for simple-query compatibility evidence and reproduction commands.

```bash
dotnet restore SearchService.slnx
dotnet build SearchService.slnx -c Release --no-restore -m:1
dotnet test SearchService.slnx -c Release --no-build -m:1
dotnet format SearchService.slnx --no-restore --verify-no-changes
```

Formatting rules are defined in `.editorconfig`, common build settings in `Directory.Build.props`, and central package versions in `Directory.Packages.props`.

## GitLab CI

The root `.gitlab-ci.yml` runs four sequential stages:

| Stage     | Verification                                            |
| --------- | ------------------------------------------------------- |
| `restore` | Restore NuGet dependencies                              |
| `build`   | Compile the solution in Release and verify formatting   |
| `test`    | Execute xUnit tests                                     |
| `docker`  | Build and inspect a Docker image using Docker-in-Docker |

The current workflow supports push pipelines for `main`, `sprint-N` branches, and `feature/*` branches, as well as merge request pipelines. Push pipelines are suppressed when an MR pipeline should take precedence to avoid duplicates.

The Docker job tags the image using the short commit SHA (for example, `search-service:<short-sha>`) but **does not push it to a container registry or deploy it**. Running Docker-in-Docker requires a compatible GitLab Runner; CI success does not imply the container was deployed.

## Development workflow

The intended team branch model for subsequent features is:

```text
main → sprint-N → feature/USXXX-description
```

Keep new implementation aligned with the responsibility boundaries above. Add interfaces, concrete adapters, and extra test projects when a real use case needs them rather than creating unused abstractions in advance. Record substantive architectural changes against **US-011** and in the team's `analysis-artifacts` repository.

## Roadmap / not yet implemented

- **US-034 — Core Search Indexing:** Canonical revision-aware UPSERT/DELETE operations are implemented and reused by US-037.
- **US-035 — Search Query Functionality:** The agreed candidate-query subset is implemented and verified as summarized above. Optional fuzzy-enabled Paperless configurations using `ADVANCED_FUZZY_SEARCH_THRESHOLD` are explicitly out of scope; the default non-fuzzy behavior is the target. Compatibility evidence is representative, not exhaustive.
- **US-036 — Additional Search Capabilities:** Highlights, viewer-restricted autocomplete with supporting documents, and lexical MORE_LIKE are implemented in Search Service. Paperless/ACL consumption, permission and freshness checks, and parity tolerances remain open.
- **US-037/US-047 — Asynchronous Projection and Indexing:** Search-side Valkey consumption/recovery, controlled fixture reconstruction, and fixture-only alias activation/recovery are implemented. Producer publication, authoritative Paperless reconstruction, concurrent-change reconciliation, and production activation remain separate work.
- **US-038 — Paperless Search Integration:** ACL integration, candidate enrichment, authoritative permission filtering, and legacy-compatible public search behavior.
- **US-039/US-040 — Validation and Cutover:** End-to-end compatibility, operational verification, and controlled legacy search retirement.
- **US-049 — Service-to-Service Security:** Approved service authentication and authorization integration.
- Production eventing, migration/cutover, ACL authorization integration, US-049 service authentication, observability, and deployment automation.

Operational cutover still requires authenticated ACL integration, document synchronization, authoritative authorization, and end-to-end verification.

## References

- **US-017:** Initialize Search Microservice — foundation and infrastructure.
- **US-010:** Search Microservice Extraction Analysis — legacy behavior and extraction boundaries.
- **US-011:** ADR — Search Microservice Architecture and Integration Strategy.
- **Dream Team `analysis-artifacts`:** project decisions and architectural diagrams.

### Asynchronous indexing consumer

Search can consume canonical `search.document-upsert.v1` and `search.document-delete.v1` events from Valkey Streams and apply the existing revision-aware indexing operation. It is disabled by default; enabling it does not configure a Paperless producer. US-047 must publish committed projections and preserve the complete event on redelivery. The event field convention for Search is one stream field named `envelope` containing the complete canonical JSON object. The stream entry ID is a transport identifier, not the event ID or revision. Additional or missing fields, oversized bodies and malformed JSON enter quarantine.

Configure the `IndexingConsumer` section, or equivalent environment variables, with `Enabled=true`, `Host`, `Port`, `Stream`, `Group`, `Consumer`, `PollMilliseconds`, `ReclaimMilliseconds`, `BatchSize`, `TimeoutMilliseconds` and `MaxPayloadBytes`. Defaults are `search.indexing.v1`, `search-indexer`, 1000 ms, 60000 ms, 10, 5000 ms and 1048576 bytes respectively; consumer identity and host must be supplied. The group is created at `0-0` when absent, so previously published entries are processed; an existing group is never reset. No stream trimming is performed.

For operational connections set `Tls=true`, `TlsHost` to the certificate hostname, and provide `Username` and `Password` via a secret configuration provider or environment. TLS uses the platform trust store and certificate validation. Insecure connections are allowed only in the Development environment, with `AllowInsecureLocal=true`, a loopback host and no credentials; this setting is intended solely for disposable local tests. Configure broker ACLs, durable persistence, backups and retention separately. Retention must preserve pending entries and the eventual replay/rebuild window; stream ACK does not delete an entry.

Run one active worker per stream and group on standalone Valkey with XAUTOCLAIM deleted-ID reporting (Valkey 7.2+). Use distinct names per environment. The worker alternates fresh reads and pending recovery. Keep the source stream and its control hashes on the same durable broker. Disable eviction, TTLs, trimming (including XADD MAXLEN/MINID) and deletion of referenced entries, provision disk and memory for retention, restrict destructive commands, back up both data and consumer groups together, and select an AOF/fsync and replication policy appropriate to the accepted loss window. Dead letters reference the original entry, including malformed and oversized entries. Keep those entries for the entire recovery period. Broker data loss requires authoritative reconciliation.

**Attempts and outcomes.** Before each engine call the worker saves an attempt and its next eligible UTC time in the group’s attempts hash. A crash or uncertain broker reply during reservation can consume one attempt even if the engine call never started. Polls, reclaim and waiting consume none. The initial call counts toward `MaximumAttempts` (default 5). Retryable failures use `InitialDelayMilliseconds` (5000) doubled per attempt, capped by `MaximumDelayMilliseconds` (60000). Actual redelivery requires both the deadline and the reclaim idle interval, plus scan/poll time. Choose a reclaim interval above normal processing duration and maintain synchronized clocks. An incompatible destination refunds the established attempt, delays that delivery and pauses this worker for the maximum delay. After restart the per-delivery deadline remains in Valkey.

Applied, duplicate and stale outcomes complete through explicit ACK and attempt cleanup. Invalid events, conflicts, terminal errors and exhausted attempts first create an immutable failure record keyed by delivery ID. Redelivery after terminal persistence retries only ACK. If the engine applied a write before a crash, US-034 accepts its duplicate. If the final reservation has an uncertain outcome the worker records that uncertainty for operator recovery. ACK does not imply immediate query visibility.

**Operations.** Use TLS, verified hostname, broker credentials and the same stream/group options for the following CLI commands. They run without starting HTTP or a worker. The status command reports pending count, oldest pending ID, attempt records, terminal, replay and missing-source totals independently of engine readiness. An ID timestamps stream insertion, not the time of first indexing. Use structured worker logs and the per-delivery attempts hash for retry reason and deadline. Terminal counts include historical records even after replay. Missing-source records require investigation and authoritative repair.

```sh
dotnet run --project src/SearchService.Api -- --indexing-status
dotnet run --project src/SearchService.Api -- --replay-indexing 1234567890-0
```

Enforce authorization with broker ACLs for the selected keys and commands. The worker needs group creation/read, reclaim, ACK, hash read/write/cleanup and scripting; deny it XADD. The producer may append only to the Search stream. Give only authorized operators XRANGE/XADD on that stream, read access to the dead-letter hash and write access to the replay audit hash. Restrict scripts and their constituent commands using broker credentials. Control hashes use `<stream>:<group>:attempts|dead|lost|replays`. Preserve them without automatic expiration. Do not grant broad administrative credentials to the application.

Replay reads the original retained envelope and appends its exact bytes as a new delivery with a fresh budget. Repeating the command for the same dead letter returns the recorded publication ID when the replay audit write completed. Valkey scripts do not roll back earlier writes after a later command error; if `XADD` succeeded but recording the replay ID failed, a retry can append a duplicate. Inspect the stream and replay audit hash after an uncertain response. Stable event IDs and US-034 revision-aware indexing make duplicate delivery safe. A failed replay can itself be selected by its new dead-letter ID. A missing source, oversized envelope or incompatible fields prevent replay. Invalid content and conflicting revisions require investigation with Paperless. Only the authoritative producer can issue a corrected revision.

US-047 must publish committed events with stable identities and revisions. The controlled fixture reconstruction and isolated activation workflow is documented in [docs/reconstruction/README.md](docs/reconstruction/README.md); it is not an authoritative Paperless backfill and does not provide production synchronization completeness.

**Verification on disposable resources.** From this repository run the following with Valkey, Elasticsearch 8.19.0 and optionally OpenSearch 2.19.7 listening on the selected loopback ports. The engines need the repository's ICU plugin configuration. The live tests create uniquely named resources and clean up only their own stream, hashes, indices and alias guards. The retry/replay provider scenario injects transient indexing outcomes while exercising the real hosted worker, broker and engine. Worker replacement exercises durable state on a running broker. Backup restore and broker storage-loss behavior require separate operational verification.

```sh
dotnet restore SearchService.slnx
dotnet build SearchService.slnx --no-restore
dotnet test SearchService.slnx --no-build --filter FullyQualifiedName~IndexingConsumerTests
export US037_TEST_DISPOSABLE=true US037_TEST_VALKEY_PORT=16379
export US037_TEST_ELASTICSEARCH=http://127.0.0.1:19200/
# Optional second provider
export US037_TEST_OPENSEARCH=http://127.0.0.1:19201/
dotnet test SearchService.slnx --no-build --filter FullyQualifiedName~IndexingConsumerLiveTests
dotnet test SearchService.slnx --no-build
dotnet format SearchService.slnx --verify-no-changes --no-restore
```
