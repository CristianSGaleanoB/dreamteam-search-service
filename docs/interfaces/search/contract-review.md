# US024 contract review

Status: review draft, not final approval. The original audit examined the query OpenAPI, three event schemas, all examples, the design and call-site matrix, against the Paperless source referenced by the baseline at commit `d2dbd040fbd5ef9ba230ac6bf78ad3bc0d0141bd`. The Search ACL remains a stub (`paperless-ngx/PaperlessAcl/src/PaperlessAcl.Search/SearchAclStub.cs:8-27`). No service integration or temporal event behavior was tested.

## Resolved findings

| Finding | Resolution and traceability |
| --- | --- |
| The OpenAPI did not state the four mode semantics and seed exclusion. | Explicit mode descriptions were added to `search-api.v1.yaml`, schemas `TextCandidatesRequest`, `TitleCandidatesRequest`, `AdvancedCandidatesRequest` and `MoreLikeCandidatesRequest`. Exact parser and relevance equivalence remain open. Original evidence: `paperless-ngx/src/documents/search/_query.py:751-779` and `search/_backend.py:995-1014`. |
| `SearchDocument` required an unused permission snapshot. | The developer approved removing `permissions` in the previous increment; the draft schema and examples no longer contain it. Paperless remains the final authorization authority. P-04 in `../../decisions.md` has not been updated and should be reconciled after review. |
| A temporary test attempted to delete the removed `permissions` property. | The obsolete assertion was corrected in the previous increment; xUnit now verifies the absent property and rejects it when supplied. The temporary suite has been retired after coverage comparison. |
| The OCR example name still implied a permission snapshot. | `examples/index-ocr-permissions-valid.json` was renamed to `examples/index-ocr-valid.json` without changing its contents. |
| The design required projection updates for authorization-only changes. | `contract-design.md`, Source changes and operations / Processing, recovery, and freshness, now recommends no event or projection revision when every projected field is unchanged. Mixed changes or changes to projected `modified` still require an UPSERT and a higher revision. Paperless always evaluates current access independently. |
| The matrix grouped permission-only changes with unconditional UPSERTs. | `call-site-matrix.md`, Writes, now distinguishes permission-only, projection-changing and mixed changes; the legacy task remains inventoried. |
| The supporting-document description did not distinguish projection membership from user/group membership. | `search-api.v1.yaml`, `GetSuggestionSupportingDocuments`, now scopes revisions to projection-affecting changes and leaves current user/group authorization to Paperless. |
| Redocly required an operation summary and a server. | All four operations now have summaries and a relative `/` server. `/` is a same-origin placeholder, not a deployment address; clients must configure the actual internal origin. |

## Open findings and risks

| Status | Finding and evidence |
| --- | --- |
| WARNING | Service authentication is required operationally, but OpenAPI has no formal security scheme and IAM is undecided (`search-api.v1.yaml`, `info.description`; `../../decisions.md`, Open decisions). |
| WARNING | Candidate counts differ from authorized counts; exact totals, arbitrary pages, changing permissions and traversal budgets require implementation and characterization (`search-api.v1.yaml`, `SearchCandidates`; `contract-design.md`, Compatibility and ordering). |
| WARNING | Autocomplete requires both current permission and term freshness, and exact authorized-frequency ranking can require exhaustive traversal (`search-api.v1.yaml`, `SuggestTerms` and `GetSuggestionSupportingDocuments`; `contract-design.md`, Autocomplete privacy). |
| WARNING | Highlights may see a different index snapshot; Paperless must recheck permission and content freshness. Relevance and highlight tolerances remain undecided (`search-api.v1.yaml`, `GetHighlights`; `contract-design.md`, Compatibility and ordering). |
| WARNING | UPSERT envelope/payload IDs and revisions, note counts and root/version identity need semantic checks beyond JSON Schema (`search-upsert.v1.schema.json`, `payload`; `search-document.v1.schema.json`, `notes`, `numNotes`, effective version fields). Current xUnit tests check single-event examples, not source-of-truth consistency. |
| WARNING | Revision allocation, publication reliability, deduplication, ordering, tombstones, concurrent rebuild and reconciliation remain proposed and unimplemented (`contract-design.md`, Processing, recovery, and freshness; `../../decisions.md`, P-05). |
| WARNING | Strict `additionalProperties: false` means adding optional fields is not automatically compatible with existing strict consumers (`search-document.v1.schema.json`, `additionalProperties`; `search-api.v1.yaml`, `TextCandidatesRequest`). A future permission snapshot needs explicit versioning and cross-repository review. |
| WARNING | Redocly 2.75.0 still reports four `security-defined` errors and 17 warnings; see the diagnostic assessment below. No rules are suppressed. |

## Verified checks

- All four modes use a discriminator and `oneOf`; textual requests allow 4096 code points and reject longer strings. Structural validation does not prove runtime search behavior (`search-api.v1.yaml`, `SearchCandidatesRequest`; `tests/SearchService.Api.Tests/Contracts/SearchApiContractTests.cs`).
- HTTP and event root IDs use positive signed 64-bit integers; correlation IDs use UUID strings. UPSERT carries a complete projection; DELETE rejects a payload (`search-document.v1.schema.json`, `rootDocumentId`; `search-upsert.v1.schema.json`; `search-delete.v1.schema.json`).
- The call-site matrix covers ordinary index writes, read modes, autocomplete, similarity, bulk selection and rebuild (`call-site-matrix.md`, Writes and Reads); the separate LLM/vector index is explicitly out of scope.
- The former reference suite ran 15 tests: 13 passed and two were skipped because full OpenAPI and RFC 3339 date-time checks were unavailable. It was removed after the equivalent xUnit checks passed.
- `dotnet test --nologo`: 56 tests passed, none failed or skipped. These include all 24 JSON examples (18 positive and six negative), inline OpenAPI examples, local references and rejection of unknown external references, schemas and constraints, formats, and the existing single-event semantic tests. They do not test authorization or temporal event ordering.
- `npx --yes --package=@redocly/cli@2.75.0 redocly lint docs/interfaces/search/search-api.v1.yaml --format=json`: exit code 1; four errors and 17 warnings, with no ignored rules. The tool ran independently; the OpenAPI draft has not passed this validation.

## Redocly diagnostic assessment

The baseline had nine errors and 17 warnings: one `no-empty-servers` at the root and four `operation-summary` errors were corrected. The remaining diagnostics, using current OpenAPI locations, are:

| Rule and severity | Locations and cause | Disposition |
| --- | --- | --- |
| `security-defined` error × 4 | Each POST: `SearchCandidates`, `SuggestTerms`, `GetSuggestionSupportingDocuments`, `GetHighlights` (lines 20, 165, 271, 380). No formal security scheme or requirement has been approved. | IAM must select and document the service mechanism, and the OpenAPI and implementation must represent and enforce it before operational publication. No `security: []` or fictitious mechanism is appropriate. A separate draft-only lint profile could downgrade this rule with an explicit rationale, provided the operational gate still enforces it; no profile or exclusion has been added. |
| `info-license` warning × 1 | `info`, line 2: no license metadata. | No repository license file or authoritative declaration was found. Confirm with project owners before adding one. |
| `no-invalid-media-type-examples` warning × 8 | `SearchCandidates` response examples `empty-response` (lines 85–90) and `page-response` (lines 93–104): three properties and a branch diagnostic for each. | Both examples pass JsonSchema.Net Draft 2020-12. See the controlled comparison below. |
| `no-invalid-media-type-examples` warning × 5 | `SuggestTerms` response example `suggestions-response` (lines 209–215): four properties and the `else` branch. | Passes JsonSchema.Net; see the controlled comparison below. |
| `no-invalid-media-type-examples` warning × 3 | `GetSuggestionSupportingDocuments` response example `support-response` (lines 320–324): two properties and the `then` branch. | Passes JsonSchema.Net; see the controlled comparison below. |

**Controlled comparison:** Redocly reports properties as unevaluated inside `then` or `else` although they are declared in the surrounding response schema. JsonSchema.Net 9.6.0, explicitly set to Draft 2020-12, accepts all four inline examples, and its tests reject inconsistent `hasMore`/`nextCursor` combinations. A disposable copy of the baseline OpenAPI in `/tmp`, with only the three response `if`/`then`/`else` blocks removed, produced nine errors and one warning: all 16 example diagnostics disappeared. Removing those blocks also weakens cursor guarantees and is not a proposed fix. This establishes a reproducible tool disagreement associated with conditionals, not an independently confirmed upstream bug or proof that every validator behaves identically. Keep the constraints and independently investigate the Redocly behavior; do not suppress the rule or mark full OpenAPI validation passed.

The existing design covers HTTP/event versioning, compatibility, transient and permanent failures, retryability, consumer review and deferred mechanisms. Strict `additionalProperties: false` means even an optional addition can break strict readers; compatibility must be verified, not assumed.

## Coverage comparison and pending decisions

| Former reference check | xUnit / independent check |
| --- | --- |
| Three Draft 2020-12 metaschemas and local UPSERT reference | `SearchIndexingContractTests` and `ContractTestData`; local registry rejects unknown remote references |
| All 24 examples and expected negative keywords | `SearchApiContractTests`, `SearchIndexingContractTests`; examples and embedded values evaluated by JsonSchema.Net |
| `oneOf`, modes, 4096 limit, cursor and extra properties | `SearchApiContractTests`, including explicit discriminator mapping |
| Numeric IDs, schema version, UUID and `date-time` | Both contract test classes; format assertion explicitly enabled, including invalid UUID and date-time tests |
| Single UPSERT ID/revision, notes and effective-version invariants | `UpsertSemanticTests`; schema tests separately confirm cross-field equality requires semantic checking |
| Complete OpenAPI 3.1 document | Redocly 2.75.0 executed independently and reported errors/warnings; it has **not passed** |

`JsonSchema.Net` 9.6.0 and `YamlDotNet` 18.1.0 are test-only dependencies, managed centrally. `dotnet restore` and `dotnet test --nologo` are reproducible with package access. The Redocly command is documented in `README.md`; its exact direct version is pinned, but `npx` requires registry access on a cold cache and does not lock transitive dependencies. No generic lint exclusions were used.

For v1 approval, Search and Paperless/ACL maintainers must ratify the proposed protocol and versioning, the P-04 root projection without permission snapshots, authorization/freshness and pagination contract, error semantics and the remaining diagnostic dispositions. P-04 in `../../decisions.md` still permits optional snapshots and is not an approved mandate to include them. IAM owns the authentication mechanism; formal specification and enforcement block operational publication. Broker selection, reliable publication, durable revision allocation, deletion protection, rebuild/reconciliation and runtime implementation belong to later integration stories. Ranking and highlight tolerances and exact count implementation require characterization and team review before cutover. Obtain cross-repository approval; tests of real ACL/service behavior, temporal event ordering and the broker remain future work.
