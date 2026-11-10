# Dream Team — Search Service Agent Guidelines

## Communication and artifact language

- Respond to the developer in **Spanish**, including investigations, implementation plans, progress summaries, and review findings.
- Keep **source code, identifiers, filenames, tests, commit messages, GitLab deliverables, and repository documentation in English**.
- Treat the GitLab issue and its acceptance criteria as the task scope. Ask for missing decisions rather than inventing team approval.

## Context to read

For nontrivial Search changes, read only the relevant parts of:

1. `README.md` — current repository state and commands.
2. `docs/overview.md` — goals and scope.
3. `docs/architecture.md` — ownership and integration boundaries.
4. `docs/legacy/search-baseline.md` — legacy behavior and characterization evidence.
5. `docs/decisions.md` — confirmed directions, proposals, and open decisions.
6. `docs/interfaces/search/README.md` — canonical contract location and status.

Read the actual code and tests before claiming that any functionality exists. Check the current branch/commit; historical line references can become stale.

## Development workflow

1. **Explore (read-only):** inspect affected interfaces, code, tests, and cross-repository consumers; report evidence and uncertainties.
2. **Plan:** propose specific files, work units, acceptance criteria, risks, and verification. For architectural or contract changes, stop for developer approval before editing.
3. **Implement:** make the smallest approved change; avoid unrelated cleanup or speculative abstractions.
4. **Verify:** run focused checks, then broader relevant checks when available. Report exact commands, results, and checks not run.
5. **Review:** inspect the final diff for accidental changes, regressions, security issues, and compatibility violations. A human approves the merge.

## Architectural constraints

- Use the current lightweight Clean Architecture: `Api` hosts HTTP/composition; `Application` contains use cases and abstractions; `Domain` remains framework-independent; `Infrastructure` contains OpenSearch and messaging adapters.
- `paperless-ngx` owns document records, users, groups, permissions, authoritative metadata, and final authorization.
- The extracted Search Service owns Search-specific projections and query execution. It must **not** connect directly to the Paperless database or treat indexed permissions as final authorization.
- Search ACL is planned in the existing `paperless-ngx/PaperlessAcl/` .NET project; a Django-facing adapter will be needed later. Do not assume the Search stub is functional.
- Main Search queries are synchronous; projection updates are intended to be asynchronous. The broker is **not yet approved**.
- Keep the separate LLM/vector index outside the Tantivy document-Search extraction unless an issue explicitly expands the scope.
- Do not remove, weaken, or skip legacy behavior tests, or delete legacy Search code, before an approved cutover.

## Contracts and change control

- The proposed canonical Search contracts live under `docs/interfaces/search/` in this repository, using language-neutral specifications.
- US024 is **specification-only**: do not add live OpenSearch clients, message consumers, a Search ACL implementation, or working query/indexing endpoints as part of that issue.
- Contracts must address the existing search modes, candidate IDs, root/version semantics, final permission checks, pagination/counts, autocomplete privacy, indexing operations, typed errors, and versioning.
- Treat contract changes as cross-repository changes. Before modifying a published schema, identify Python/ACL/.NET consumers, explain compatibility, and request human approval.
- Never turn a proposed mechanism (e.g., Valkey Streams, monotonic revisions, cursors, tombstones, JWT) into a confirmed decision without explicit approval.

## Verification and safety

- Write tests and representative examples for changed behavior or schemas. Do not claim tests passed without running them.
- Prefer `dotnet build`, `dotnet test`, and `dotnet format --verify-no-changes` when applicable; use the repository's actual solution and available tools.
- No secrets in logs, prompts, commits, or examples. Do not modify production systems or run destructive commands without approval.
- Clearly separate **IMPLEMENTED**, **VERIFIED**, **PROPOSED**, **NOT FOUND**, and **DECISION REQUIRED** in technical reports.
- Provide concise final reports in Spanish: changed files, acceptance criteria, executed checks/results, risks, and outstanding decisions.
