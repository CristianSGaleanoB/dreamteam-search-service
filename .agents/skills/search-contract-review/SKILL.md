---
name: search-contract-review
description: Review versioned Search API and indexing event contracts for compatibility with legacy Paperless-ngx semantics and the Search ACL boundary. Use when evaluating US024 contracts or later changes to published Search schemas, examples, and DTOs; not for implementing OpenSearch or broker infrastructure.
---

# Search Contract Review

## Goal

Perform a reproducible, read-only review of Search interface proposals against source evidence, legacy behavior, and cross-repository consumers.

## Inputs

- The GitLab issue and acceptance criteria.
- `docs/legacy/search-baseline.md`, `docs/architecture.md`, `docs/decisions.md`.
- Proposed files in `docs/interfaces/search/` and representative examples, when present.
- Relevant consumer implementations or source references from Paperless and PaperlessAcl, when available.

## Procedure

1. **Confirm scope and status.** List schemas, examples, commits/branches, and consumers inspected. Clearly distinguish draft contracts from approved published versions.
2. **Check operation coverage.** Verify basic/title/advanced/similarity queries, autocomplete, ordered candidate IDs, highlights, filter/sort/pagination semantics, UPSERT/DELETE, batch operations, and rebuild/recovery needs.
3. **Check security boundaries.** Verify that final authorization belongs to Paperless, unauthorized candidates cannot reach API responses, and autocomplete cannot reveal private terms.
4. **Check projection semantics.** Require root identity, effective content, searchable metadata, version/revision conventions, permission snapshot semantics, and no binary payloads in events.
5. **Check protocol safety.** Verify versioning, error categories, request and response validation, duplicate/stale/delete event handling, and a documented compatibility policy.
6. **Validate mechanically if possible.** Use available schema/OpenAPI validators and project tests only if the tools and specifications actually exist. Capture command, exit code, and output summary. Do not fabricate validation results or invent missing tools.
7. **Report findings in Spanish.** Separate blocking contract defects, questions requiring human decisions, nonblocking improvements, and checks not run. Include exact file/line references for code-based claims.

## Output format

Produce a concise Spanish report with:

1. **Resumen y estado:** reviewed artifacts and approval status.
2. **Cobertura de operaciones:** covered / missing / ambiguous.
3. **Compatibilidad y seguridad:** authorization, autocomplete, counts, revisions, errors.
4. **Validación ejecutada:** commands and results, or explicit limitations.
5. **Hallazgos priorizados:** blocker / warning / suggestion.
6. **Decisiones pendientes:** options and recommended owner.

Do **not** implement, modify, commit, or approve contract changes as part of this review unless the developer explicitly requests a separate implementation step.
