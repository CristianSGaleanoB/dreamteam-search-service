# Paperless-ngx Legacy Search — Characterization Baseline

**Purpose:** Preserve independently observable behavior when replacing the local Tantivy-backed document index.  
**Evidence basis:** Paperless-ngx source excerpts, the team's read-only Search investigation, `search-service-baseline.md`, and the team's reported focused pytest run.  
**Important:** Source paths below refer to the **Paperless-ngx repository**, not this Search Service repository. Verify paths/line numbers against the exact commit being changed.

## Established query semantics

| Area | Behavior to preserve | Legacy evidence |
| --- | --- | --- |
| Search mode selection | At most one of `text`, `title_search`, `query`, or `more_like_id` is active; no mode means ordinary listing. | `src/documents/views.py`; `src/documents/tests/test_api_search.py` |
| Length limit | Textual query inputs accept up to 4096 characters inclusive; longer inputs are rejected before parsing. | `src/documents/tests/test_api_search_query_length.py` |
| Full text | `text` searches title and effective content, without structured field syntax. | `src/documents/search/_backend.py`; `src/documents/tests/search/test_backend.py` |
| Title | `title_search` targets title and supports the legacy matching behavior. | `src/documents/search/_query.py`; `src/documents/tests/test_api_search.py` |
| Advanced | `query` supports the legacy field-aware parser; it is not equivalent by default to OpenSearch `query_string`. | `src/documents/search/_query.py`, `_fields.py` |
| Results | Search returns candidate IDs; Paperless intersects with an authorized root-document queryset before returning document objects. | `src/documents/views.py`; `src/documents/search/_backend.py` |
| Ordering | Preserve relevance versus explicit sort behavior and stable document ordering after authorization. | `src/documents/search/_backend.py` (`SORT_FIELD_MAP`, `search_ids`); API tests |
| Pages and counts | Counts and pages exposed by Paperless reflect **authorized** candidates; raw search-engine totals cannot be returned unchanged. | `src/documents/views.py`; `TantivyRelevanceList` |
| Root/versions | Only root documents appear as API search results; a root uses its latest version's effective text. | `src/documents/search/_backend.py` (`_build_tantivy_doc`); version tests |
| Autocomplete | Produces suggested **words**, not candidate document IDs; the current backend applies permission-aware filtering. | `src/documents/search/_backend.py` (`autocomplete`) |
| Similarity | `more_like_id` uses a seed document and returns similar IDs excluding that seed; Paperless validates seed visibility. | `src/documents/views.py`; `src/documents/search/_backend.py` (`more_like_this_ids`) |

See [query compatibility](query-compatibility.md) for parser behavior, counterexamples and provider verification gaps.

## Searchable public fields

The checked source `src/documents/search/_fields.py` declares:

`title`, `content`, `correspondent`, `document_type` (`type`), `storage_path` (`path`), `original_filename`, `tag`, `checksum`, `asn`, `page_count`, `num_notes`, `created`, `modified`, `added`, `notes.user`, `notes.note`, `custom_fields.name`, and `custom_fields.value`.

Internal Tantivy fields used for sorting, CJK behavior, simple text matching, autocomplete, and permission filtering are implementation details. The replacement must preserve observable operations, **not** copy the Tantivy index schema into the public API.

## Indexing inventory (summary)

Document Search writes originate from consumption-finished signals, document API create/update/delete paths, notes changes, version removal, re-OCR, deferred Celery tasks, bulk edits/deletes, trash restoration, Django admin, and the index rebuild management command. The implementation uses single and batch index updates and idempotent deletion at the Tantivy level.

For the new service, use an agreed SearchDocument projection and UPSERT/DELETE operations. Batch and rebuild behavior must be covered by the contract inventory even if delivered by later user stories.

**Out of scope:** Paperless's separate LLM/vector index (`paperless_ai.indexing`) must not be mistaken for the Tantivy document-search index.

## Authorization safety

- Paperless owns final permission evaluation and must filter each candidate set before rendering documents.
- Owner, directly granted viewers, group-granted viewers, and unowned-document rules are characterized in `src/documents/tests/search/test_paperless_authorization_boundary.py`.
- Legacy permission fields are absent from the v1 SearchDocument projection. Paperless checks current permissions.
- Autocomplete requires an explicit privacy-preserving design because suggestions are words: a final document-ID intersection does not automatically protect them.
- Pagination and authorized counts require a specific design when many candidates are later rejected by Paperless.

## Root revisions and asynchronous updates

The legacy model's `modified` timestamp and content version index do **not** provide a proven monotonic per-root revision covering all metadata, permissions, and deletion events. A revision/ordering mechanism and stale-event rejection are **proposals for US024 design**, not already implemented legacy behavior.

The target indexing path is asynchronous; many existing Tantivy writes are synchronous. The contract must reflect the **target** delivery model without claiming it is already present in the monolith.

## Reported test evidence

The team reported running:

```bash
uv run pytest \
  src/documents/tests/test_api_search.py \
  src/documents/tests/test_api_search_query_length.py \
  src/documents/tests/search/test_backend.py \
  src/documents/tests/test_api_search_errors.py \
  src/documents/tests/search/test_paperless_authorization_boundary.py
```

Reported outcome: **130 passed, 0 failed**, in 65.51 seconds, with 8 workers (Python 3.12.3; Django 5.2.16). These are **legacy characterization tests**, not tests of Search Service or the Search ACL. No overall coverage percentage can be inferred from this summary. Record a commit hash before treating line references as immutable evidence.

## Contract-design checkpoints

- [ ] Preserve all supported query modes and query-length/error behavior.
- [ ] Return candidate root IDs and optional rank, score, and highlights without transferring authoritative document objects.
- [ ] Prevent unauthorized document and autocomplete-term disclosure.
- [ ] Define a method to preserve authorized pagination and counts.
- [ ] Specify effective content, metadata, permissions snapshot, root identity, and revision semantics.
- [ ] Define UPSERT/DELETE, batch/rebuild coverage, and typed transient versus permanent failures.
- [ ] Verify every read/write call site against the final contract inventory.
