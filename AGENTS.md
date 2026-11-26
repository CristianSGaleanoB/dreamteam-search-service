# Dream Team — Search Service Agent Guidelines

## Communication and artifact language

- Respond to the developer in **Spanish**, including investigations, implementation plans, progress summaries, and review findings.
- Keep **source code, identifiers, filenames, tests, commit messages, GitLab deliverables, and repository documentation in English**.
- Treat the GitLab issue and its acceptance criteria as the task scope. Report material unresolved decisions and seek approval where they affect the work.

## Context to read

For nontrivial Search changes, read only the relevant parts of:

1. `README.md` — current repository state and commands.
2. `docs/overview.md` — goals and scope.
3. `docs/architecture.md` — ownership and integration boundaries.
4. `docs/legacy/search-baseline.md` — legacy behavior and characterization evidence. For query changes also read `docs/legacy/query-compatibility.md`.
5. `docs/decisions.md` — confirmed directions, proposals, and open decisions.
6. `docs/interfaces/search/README.md` — canonical contract location and status.

Read the actual code and tests before claiming that any functionality exists. Check the current branch/commit; historical line references can become stale.

## Development workflow

1. **Explore (read-only):** inspect affected interfaces, code, tests, and cross-repository consumers; report evidence and uncertainties.
2. **Plan:** propose specific files, work units, acceptance criteria, risks, and verification. Obtain approval for new architectural or contract changes. Execute an already approved plan within its scope.
3. **Implement:** make the smallest approved change; avoid unrelated cleanup or speculative abstractions.
4. **Verify:** run focused checks, then broader relevant checks when available. Report exact commands, results, and checks not run.
5. **Review:** inspect the final diff for accidental changes, regressions, security issues, and compatibility violations. A human approves the merge. Commits, pushes, merges, rebases, resets, and branch changes require explicit developer authorization.

## Architectural constraints

- Use the current lightweight Clean Architecture: `Api` hosts HTTP/composition; `Application` contains use cases and abstractions; `Domain` remains framework-independent; `Infrastructure` owns engine and messaging adapters.
- `paperless-ngx` owns document records, users, groups, permissions, authoritative metadata, and final authorization.
- The extracted Search Service owns Search-specific projections and query execution. It must **not** connect directly to the Paperless database or treat indexed permissions as final authorization.
- US-045 implements a query adapter in `paperless-ngx/PaperlessAcl/`. Check the target revision and host wiring before claiming integration.
- Main Search queries are synchronous; projection updates are intended to be asynchronous. Consult `docs/decisions.md` for engine and messaging choices.
- Keep the separate LLM/vector index outside the Tantivy document-Search extraction unless an issue explicitly expands the scope.
- Do not remove, weaken, or skip legacy behavior tests, or delete legacy Search code, before an approved cutover.

## Contracts and change control

- The proposed canonical Search contracts live under `docs/interfaces/search/` in this repository, using language-neutral specifications.
- Keep contract-only changes scoped to specifications, examples, compatibility review, and validation. Runtime activation requires its own scope and verification.
- Contracts must address the existing search modes, candidate IDs, root/version semantics, final permission checks, pagination/counts, autocomplete privacy, indexing operations, typed errors, and versioning.
- Treat contract changes as cross-repository changes. Before modifying a published schema, identify Python/ACL/.NET consumers, explain compatibility, and request human approval.
- Never turn a proposed mechanism (e.g., revision allocation, cursors, tombstones, JWT) into a confirmed decision without explicit approval.

## Verification and safety

- Write tests and representative examples for changed behavior or schemas. Do not claim tests passed without running them.
- Prefer `dotnet build`, `dotnet test`, and `dotnet format --verify-no-changes` when applicable; use the repository's actual solution and available tools.
- No secrets in logs, prompts, commits, or examples. Do not modify production systems or run destructive commands without approval.
- Identify the evidence for implementation (component code), integration (connected components on the target revision), and operation (verified deployed flow). Clearly separate **IMPLEMENTED**, **VERIFIED**, **PROPOSED**, **NOT FOUND**, and **DECISION REQUIRED** in technical reports.
- Provide concise final reports in Spanish: changed files, acceptance criteria, executed checks/results, risks, and outstanding decisions.
