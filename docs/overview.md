# Search Service — Overview

**Project:** Dream Team / Software Development 6 Capstone  
**Status:** Provider-backed indexing and candidate queries, asynchronous event consumption, controlled reconstruction, fixture activation, and authoritative activation of signed Paperless snapshots are implemented. Production cutover remains pending.

**Primary migration reference:** US010 (analysis), US011 (architecture ADR), US017 (service initialization), US024 (contracts)

## Objective

Incrementally extract the document-search capability from Paperless-ngx into an independently deployable ASP.NET Core (.NET 10) service using the provider direction in [decisions.md](decisions.md), while preserving the observable legacy search experience. This is a Strangler Fig migration, not a rewrite of document ownership or access-control rules.

## System responsibilities

- **Paperless-ngx:** source of truth for documents, versions, metadata, users/groups, and permissions; final search-result authorization, document hydration, and API rendering.
- **Search ACL (target role):** translates Paperless-facing requests and changes to versioned Search contracts and maps external failures back to legacy-compatible behavior. The chosen implementation location is the existing `paperless-ngx/PaperlessAcl/` .NET project, with Django delegation still pending.
- **Search Service:** stores a derived searchable projection in the configured index, executes queries, and returns candidate root document IDs and relevant search metadata. It never writes the Paperless database.

## Integration direction

- **Queries:** Paperless → Search ACL → synchronous Search API → configured engine; Paperless performs final authorization.
- **Indexing:** Paperless projects authoritative changes → asynchronous UPSERT/DELETE delivery → Search Service → configured engine. Valkey Streams is selected. Search-side consumption, retry and recovery are implemented; Paperless publication, reconciliation and a signed reconstruction snapshot are provided by US-047; production qualification remains open.
- **Legacy fallback:** preserve the Tantivy route until replacement behavior has been validated and cutover approved.

## Legacy capabilities to preserve

Full text, title-only search, advanced query syntax and metadata fields, relevance and explicit sorting, pagination, highlighting, autocomplete, More Like This, bulk selection, root-document/version semantics, and authorization safety. Refer to [the legacy baseline](legacy/search-baseline.md) for checked behavior and source pointers.

## Current implementation boundary

The service has provider-backed Elasticsearch/OpenSearch indexing/query components, an opt-in Valkey Streams consumer with durable retry and terminal-failure state, and a controlled reconstruction workflow with Development-loopback-only fixture activation, authoritative activation of signed Paperless snapshots, and explicit recovery. Production alias cutover and production qualification are **not** established. OCR ACL's temporary EchoWorker does not constitute a Search implementation. See [the reconstruction procedure and limitations](reconstruction/README.md).

## Documentation map

- [Architecture and integration boundaries](architecture.md)
- [Legacy Search baseline](legacy/search-baseline.md)
- [Decisions and unresolved questions](decisions.md)
- [Contract specification directory](interfaces/search/README.md)
- [Repository agent guidelines](../AGENTS.md)

## Scope of US024

Specify the read/write operation inventory, public query and result contracts, SearchDocument projection, asynchronous update envelope, error/retry semantics, versioning rules, examples, and validation. **Do not implement service behavior or Search ACL during US024.**
