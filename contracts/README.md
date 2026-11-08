# Search contracts (US020)

These versioned local schemas make the Search integration reproducible in an
isolated checkout. `SearchService.Contract.Tests` validates every example and
strictly rejects unsupported fields without a broker, storage engine, or
Paperless runtime.

## Quick path

1. Run `dotnet test SearchService.slnx -c Release` from the service root.
2. Change a schema and its example together only for a compatible v1 update.
3. Introduce a new versioned schema for a breaking change; do not overwrite v1.

## Integration boundary

| Flow | Contract | Responsibility |
| --- | --- | --- |
| Async projection | `events/search-projection-upsert.v1` | Project searchable document data after document or OCR lifecycle changes. |
| Async removal | `events/search-projection-delete.v1` | Remove a projected document while preserving document-version ordering. |
| Sync candidate query | `queries/search-query-request.v1` and `search-query-response.v1` | Return ranked candidates to Paperless. |

Every event has an event identity, correlation and causation identities, an
idempotency key, an occurrence time, and `schemaVersion: "1.0"`. Consumers use
`documentVersion` to reject stale deliveries and `idempotencyKey` to make a
redelivery safe. The transport, retries, and storage implementation are
intentionally not selected by this contract.

## Projection data and binary boundary

An UPSERT contains the searchable projection: document ID and version, title,
OCR-derived `content`, creation and modification timestamps, correspondent,
document type, archive serial number, and tags. `content` is normal searchable
UTF-8 text. The contract does not reject text by character pattern: legitimate
searchable text can resemble Base64. Instead, strict schemas reject document
bytes, archive bytes, other binary fields, and `contentEncoding` or
`contentTransferEncoding` metadata that would reinterpret text as an encoded
document. A DELETE carries only the document identity and version so it cannot
accidentally reintroduce searchable content.

## Query contract

The request records `FULL_TEXT` and `PHRASE` modes, one-based `page`, bounded
`pageSize`, and ordering (`RELEVANCE` or `CREATED_DESC`). The response returns
that page's ordered candidate hits, including document ID, score, rank, and
title/content highlights. A zero-result page is represented as `totalHits: 0`
and `hits: []`.

Search does not receive user or permission claims and does not authorize a
user. Its hits are candidates only. Paperless is authoritative for final
permission filtering, including missing or stale candidate IDs, before any
document is returned to a caller.

## Scope

These contracts do not define an HTTP route, message broker, worker, search
engine, index mapping, or an OpenSearch/Elasticsearch adapter. The red,
out-of-solution behavior guide in `tests/SearchService.Behavior.Guide` is the
next implementation target; its README records the exact expected failure.
