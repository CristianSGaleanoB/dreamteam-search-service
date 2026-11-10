# Search Migration — Decisions and Open Questions

**Updated:** 2026-11-05  
**Purpose:** Make current direction visible to developers and agents. **Proposal != approval.** Entries marked `OPEN` or `PROPOSED` must not be implemented as settled team choices.

## Established direction

| ID | Decision / constraint | Status | Basis |
| --- | --- | --- | --- |
| D-01 | Search Service uses .NET 10 and plans OpenSearch. | ESTABLISHED | Search ADR US011; Search Service foundation |
| D-02 | Paperless owns authoritative documents, metadata, user/group permissions, final authorization, and API response rendering. | ESTABLISHED | Search ADR and legacy characterization |
| D-03 | Search migration includes all current document-Search capabilities; implementation may be incremental. | TEAM CONFIRMED | Dream Team backlog discussion |
| D-04 | Query path is synchronous; document projection updates are asynchronous. | ESTABLISHED DIRECTION | US011; US024 context |
| D-05 | US024 defines specifications/contracts only, not running endpoints, adapters, or brokers. | TEAM CONFIRMED | US024 scope discussion |
| D-06 | Search ACL is to be implemented in the existing `paperless-ngx/PaperlessAcl/` .NET project, following OCR's organizational precedent. | TEAM DIRECTION | Developer confirmation, 2026-11-05 |
| D-07 | Search contracts' proposed canonical source is `search-service/docs/interfaces/search/`, independent of Python and .NET DTO implementations. | WORKING AGREEMENT | Developer/Codex discussion; confirm against any Wiki rule requiring another folder |
| D-08 | Agent/developer conversation and prompts are in Spanish; repository artifacts, code, documentation, and issue content are in English. | TEAM MEMBER PREFERENCE | Developer instruction |

## Proposed design for US024 — not yet approved

| ID | Proposal | Rationale / review condition |
| --- | --- | --- |
| P-01 | REST/JSON + versioned OpenAPI for synchronous query contracts. | Simplicity for Python/.NET consumers; compare alternatives and record justification. |
| P-02 | JSON Schema + versioned envelope for UPSERT/DELETE events. | Language-neutral contract and reusable OCR envelope conventions; transport-independent. |
| P-03 | API v1 and event major versions visible on the wire, with documented additive/breaking changes. | Explicit evolution and consumer compatibility tests. |
| P-04 | Index projection includes only root documents with effective text, searchable metadata, and optional permission snapshots for candidate narrowing. | Preserve legacy behavior while keeping Paperless final authorization. |
| P-05 | Per-root monotonic revision and stale-event rejection, including delete protection. | Prevent out-of-order resurrection; assignment/persistence mechanism requires separate design. |
| P-06 | Ordered batches / opaque continuation for candidate retrieval; authorization before user-visible pagination/counts. | Search engine totals can differ from Paperless-authorized totals. |
| P-07 | Autocomplete must validate visibility of supporting root documents or use an equivalent privacy-safe mechanism. | Suggestions are words, and permissions may change after indexing. |
| P-08 | Typed query validation, unavailability, timeout and indexing-failure codes, with retryability rules. | Preserve understandable Paperless errors; avoid leaking OpenSearch internals. |
| P-09 | A published contract change is reviewed by both producer and consuming ACL/monolith maintainers; consumers pin a compatible revision. | Avoid diverging contract copies across repositories. |

## Open decisions and ownership

| Priority | Decision required | Suggested next action |
| --- | --- | --- |
| HIGH | Approve Search ACL's deployment/runtime placement and how Django reaches it. | Confirm separate .NET HTTP host and feature flag/rollback plan in the Search ACL story. |
| HIGH | Authorized result counts and pagination without leaking private documents. | Design and characterize cases with unauthorized candidates preceding permitted candidates. |
| HIGH | Autocomplete privacy after permission changes. | Test word suggestions against freshly revoked access. |
| HIGH | Define projection revision allocation and durable deletion protection. | Compare transaction-scoped revision/outbox strategies; do not rely solely on `modified`. |
| MEDIUM | Choose Search broker and publication reliability policy (Valkey Streams is a candidate, **not approved**). | Compare existing Valkey capabilities with alternatives; an ADR is appropriate if approved. |
| MEDIUM | Choose inter-service authentication for ACL → Search Service. | Coordinate with the IAM architecture; no secret or mechanism yet approved. |
| MEDIUM | Finalize versioning, error schemas, exact sorting/field semantics, and acceptable engine differences. | Draft examples and compare against legacy characterization tests. |
| MEDIUM | Confirm whether a shared interface folder is mandated elsewhere in the Wiki. | Check team documentation before publishing US024. |

## Change procedure

1. Record evidence and affected call sites before proposing a change.
2. Mark the entry `PROPOSED` with alternatives, risks, and owner.
3. Obtain explicit human approval; record the approving issue/MR/ADR and date.
4. Update schemas, examples, tests, and consumers together, preserving major-version rules.
5. Mark prior decisions `SUPERSEDED`, not silently delete their history.

## Pending documentation correction

`README-SearchService.md` contains a project-dependency summary whose Domain and Infrastructure bullets conflict with the correct explanatory paragraph. Correct the README in a separately reviewed documentation update; do not use the inaccurate bullets as architecture instructions.
