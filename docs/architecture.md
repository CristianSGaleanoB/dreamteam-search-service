# Search Service — Architecture and Integration Boundaries

**Scope:** Architectural direction and current implementation status, not a claim that planned Search flows are working.

## Intended component layout

```text
paperless-ngx repository
├── Django monolith (Python)
│   └── Future Search-facing legacy adapter / delegation point
└── PaperlessAcl/ (.NET application, separate runtime)
    ├── PaperlessAcl.Search/       # Search ACL implementation location
    └── PaperlessAcl.Service/      # HTTP host; Search query route awaits integration

search-service repository (.NET 10)
├── SearchService.Api/             # HTTP API and composition root
├── SearchService.Application/     # Query/indexing use cases and ports
├── SearchService.Domain/          # Search domain types and invariants
└── SearchService.Infrastructure/  # Engine and messaging adapters
```

A directory inside the Paperless repository is **not** necessarily part of the Django process. Current OCR ACL infrastructure builds the `acl` Docker service from `PaperlessAcl/`, runs an independent ASP.NET application, and is called by Python over HTTP. The Search ACL should reuse that organization as approved for the project, with a query client available on the US-045 feature revision.

## Query flow (target)

1. Paperless receives a search request and applies legacy-compatible validation and seed-document authorization.
2. Its Search-facing adapter delegates to `PaperlessAcl.Search` via the agreed internal transport.
3. The Search ACL maps the legacy request to a versioned Search API contract, applies client timeouts/error translation, and calls Search Service.
4. Search Service queries the configured engine and returns ordered **candidate root document IDs** with optional score and absolute candidate rank.
5. Paperless filters candidates against current authoritative permissions, handles authorized count/pagination, hydrates documents, and serializes its normal API response.

**Privacy exception:** autocomplete returns words, not documents; it needs an authorization-safe protocol to avoid leaking terms from private documents. This is an unresolved US024 design point.

## Indexing flow (target)

1. A Paperless document/root changes in a way that affects the searchable projection.
2. Paperless creates a SearchDocument snapshot and an UPSERT/DELETE event using versioned contracts; the commit/publication reliability boundary remains to be implemented by the producer story.
3. The future Paperless publishing path sends committed events through Valkey Streams.
4. Search Service consumes the event, validates the envelope, applies the US-034 revision/idempotency operation, and updates its derived search index.
5. Search can reconstruct an isolated generation and atomically activate a fixture generation only in an explicitly confirmed Development loopback environment. Authoritative Paperless retrieval, concurrent-change reconciliation, and production activation are not implemented.

**Open integration:** reliable Paperless publication, revision allocation, the authoritative snapshot boundary, and replay/reconciliation semantics must be agreed with US-047. Search-side Valkey delivery, bounded retry/dead-letter handling, controlled fixture reconstruction, and fixture-only alias activation/recovery are implemented; production completeness is not established.

## Current code versus target

| Component | Observed state | Target responsibility |
| --- | --- | --- |
| Search Service (.NET) | Candidate query path, provider-backed indexing operations, opt-in Valkey consumer/recovery, isolated reconstruction, Development-loopback-only fixture activation, and authoritative activation/recovery of signed Paperless snapshots | Validate production synchronization and operational cutover with the target deployment |
| Paperless Search | Local Tantivy backend and existing search APIs | Maintain behavior during Strangler Fig cutover |
| `PaperlessAcl.Search` | US-045 query HTTP adapter, validation and typed outcomes at `98fcb95` | Integrate query delegation and event publication |
| `PaperlessAcl.Service` | Registers OCR dependencies and maps OCR endpoints | Host Search ACL endpoints when implemented |
| Paperless OCR adapter | `AclOcrParser` delegates through HTTP behind feature flag | Reference pattern; not a Search implementation |
| OCR event flow | Valkey Streams plus S3 and a temporary EchoWorker in the supplied compose | OCR-specific; does **not** constitute approval of Search transport |

## Separation of stories

- **US024 — Contracts:** specify schemas, examples, operation inventory, semantics, and validation. No live integration.
- **Search ACL:** distinguish the implemented query client from host integration and future asynchronous publishing.
- **Search Service implementation stories:** implement provider-specific indexing, queries, index management, and asynchronous consumption.
- **US038 — Monolith integration:** connect actual Paperless Search read/write call sites to the new ACL and preserve authorization/fallback.

## Architecture guardrails

- Do not pass Django ORM objects over service boundaries.
- Do not share the Paperless database with Search Service or trust its index as authorization authority.
- Do not expose raw OpenSearch-specific query internals as the stable public contract.
- Do not treat the separate Paperless AI/LLM index as part of document Search without a separate decision.
- Do not remove Tantivy until behavior, security, operations, and rollback are verified.

For accepted and open decisions, see [decisions.md](decisions.md).
