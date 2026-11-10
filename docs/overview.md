# Search Service — Overview

**Project:** Dream Team / Software Development 6 Capstone  
**Status:** Service foundation exists; Search behavior is not implemented yet  
**Primary migration reference:** US010 (analysis), US011 (architecture ADR), US017 (service initialization), US024 (contracts)

## Objective

Incrementally extract the document-search capability from Paperless-ngx into an independently deployable ASP.NET Core (.NET 10) service backed by OpenSearch, while preserving the observable legacy search experience. This is a Strangler Fig migration, not a rewrite of document ownership or access-control rules.

## System responsibilities

- **Paperless-ngx:** source of truth for documents, versions, metadata, users/groups, and permissions; final search-result authorization, document hydration, and API rendering.
- **Search ACL (future):** translates Paperless-facing requests and changes to versioned Search contracts and maps external failures back to legacy-compatible behavior. The chosen implementation location is the existing `paperless-ngx/PaperlessAcl/` .NET project, integrated with a minimal Django-facing adapter.
- **Search Service:** stores a derived searchable projection in OpenSearch, executes queries, and returns candidate root document IDs and relevant search metadata. It never writes the Paperless database.

## Integration direction

- **Queries:** Paperless → Search ACL → synchronous Search API → OpenSearch; Paperless performs final authorization.
- **Indexing:** Paperless projects authoritative changes → asynchronous UPSERT/DELETE delivery → Search Service → OpenSearch. The precise broker and delivery mechanism are still to be approved.
- **Legacy fallback:** preserve the Tantivy route until replacement behavior has been validated and cutover approved.

## Legacy capabilities to preserve

Full text, title-only search, advanced query syntax and metadata fields, relevance and explicit sorting, pagination, highlighting, autocomplete, More Like This, bulk selection, root-document/version semantics, and authorization safety. Refer to [the legacy baseline](legacy/search-baseline.md) for checked behavior and source pointers.

## Current implementation boundary

US017 provided the four-project .NET service skeleton, a `GET /health` liveness check, Docker build, basic xUnit test, and GitLab CI. OpenSearch connectivity, document indexing, search API, event delivery, and Paperless Search integration are **not** established by that foundation. OCR ACL's temporary EchoWorker does not constitute a Search implementation.

## Documentation map

- [Architecture and integration boundaries](architecture.md)
- [Legacy Search baseline](legacy/search-baseline.md)
- [Decisions and unresolved questions](decisions.md)
- [Contract specification directory](interfaces/search/README.md)
- [Repository agent guidelines](../AGENTS.md)

## Scope of US024

Specify the read/write operation inventory, public query and result contracts, SearchDocument projection, asynchronous update envelope, error/retry semantics, versioning rules, examples, and validation. **Do not implement service behavior or Search ACL during US024.**
