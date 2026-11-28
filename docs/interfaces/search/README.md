# Search Interfaces — Canonical Contract Directory

**Status:** REVIEW DRAFT — [search-api.v1.yaml](search-api.v1.yaml) and the indexing schemas [SearchDocument](search-document.v1.schema.json), [UPSERT](search-upsert.v1.schema.json), and [DELETE](search-delete.v1.schema.json) are proposed for review. Candidate models and component tests implement part of the draft. Formal ratification and operational integration remain pending.

SearchDocument carries three optional permission fields (`ownerId`, `viewerUserIds`, `viewerGroupIds`) used only to narrow autocomplete to the requesting viewer. They are a snapshot that can lag; Paperless remains the final document authorization authority.

Operational calls require authenticated and authorized service clients. The IAM mechanism remains undecided, and the draft does not yet formally declare an OpenAPI security scheme; tooling cannot enforce authentication from this specification alone. Autocomplete requires both current document visibility and current term freshness checks before public disclosure.

The OpenAPI `servers` entry `/` is a relative same-origin placeholder, not an approved deployment address. Deployments and clients must configure the actual internal Search Service origin. IAM's approved mechanism must be formally specified and enforced before operational publication.

This directory is intended to be the single authoritative source for language-neutral Search integration contracts used by Paperless-ngx, `PaperlessAcl.Search`, and Search Service. Python and C# DTOs must implement the same approved contract rather than becoming competing contract definitions.

## Artifacts and review work

- Review and approve the draft OpenAPI description for synchronous Search queries, autocomplete, and similar-document search.
- Review the draft JSON Schemas and representative valid and invalid examples for SearchDocument and UPSERT/DELETE.
- Contract compatibility/versioning and error semantics documentation.
- A call-site coverage matrix mapping legacy read/write operations to the new contract.
- Review contract validation results; no live OpenSearch or broker is required for US024.

## Contract validation

From the Search Service repository root, run:

```sh
dotnet restore
dotnet test --nologo
npx --yes --package=@redocly/cli@2.75.0 redocly lint docs/interfaces/search/search-api.v1.yaml
```

The test project evaluates Draft 2020-12 schemas and examples with local references and format assertions. Redocly validates and lints OpenAPI separately; its recommended rules currently report errors and warnings, documented in [contract-review.md](contract-review.md). The fixed CLI version avoids a global installation, but `npx` still needs registry access on a cold cache and does not pin transitive dependencies. CI integration and a dependency-locking policy remain future work.

## Required invariants

1. Contract names and fields are in English, serialized consistently (camelCase unless formally changed).
2. Support text, title, structured query, and More Like This semantics without leaking Tantivy or Django implementation types.
3. Preserve candidate root IDs and authoritative Paperless authorization; never return "authorized documents" as a decision of Search Service.
4. Prevent private autocomplete terms from leaking through the agreed protocol.
5. Distinguish user-visible authorized counts from pre-authorization service candidate totals.
6. Use root identity, effective-content provenance, and ordered/revisioned indexing updates; decide the concrete revision strategy separately.
7. Do not send original files, archive PDFs, thumbnails, or other document binaries in indexing events.
8. Specify errors, retryability, and supported contract revisions explicitly.

## Publication rule

Before publishing a v1 contract, confirm the file location with the team, obtain review from the Search/ACL sides, validate examples, and document all unresolved interoperability issues. A protocol schema alone does not prove a functioning integration.

See [legacy behavior](../../legacy/search-baseline.md) and [decisions](../../decisions.md).
