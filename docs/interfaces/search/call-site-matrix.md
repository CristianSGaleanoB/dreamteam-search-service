# Legacy Search call-site matrix

Status: **inventory verified against the local `paperless-ngx` checkout at `d2dbd040fbd5ef9ba230ac6bf78ad3bc0d0141bd`; contract operations and ownership are proposed**. Paths below are repository-relative and line numbers can change. Every row belongs to repository `paperless-ngx`. `ACL` means the future Search ACL; Paperless remains responsible for invoking it and final authorization.

The ordinary document index is Tantivy. The separate LLM/vector index is outside this contract: `src/documents/tasks.py:336-341`, `:460-462`, `:754-766` and `src/documents/signals/handlers.py:1420-1446` call `paperless_ai.indexing` independently. The AI suggestions task at `tasks.py:752` also updates the ordinary document index and is included below.

## Writes

For single `add_or_update` and `remove`, lock exhaustion schedules a deferred task and returns normally; other errors can propagate (`src/documents/search/_backend.py:678-734`). Batch writes can raise `SearchIndexLockError` (`_backend.py:1064-1081`). Tasks at `tasks.py:91-142` retry lock errors up to five times with backoff and jitter. The table identifies exceptions where behavior differs.

| File and line; caller | Legacy operation and inputs | Output / error behavior | Proposed operation and migration responsibility |
| --- | --- | --- | --- |
| `src/documents/apps.py:24-32`; `DocumentsConfig.ready`; `src/documents/signals/handlers.py:795-803`, `add_to_index` | Consumption finished; document or version maps to root, upsert | No search result; single-write lock fallback applies | Root `UPSERT`; Paperless triggers projection, ACL publishes |
| `src/documents/tasks.py:91-120`; `index_document` | Deferred document ID lookup and batch upsert | Missing document skipped; lock errors retried; other failures propagate | `UPSERT`; Paperless triggers, ACL publishes |
| `src/documents/tasks.py:123-142`; `remove_document_from_index` | Deferred ID removal | Repeated removal is a no-op; lock errors retried | `DELETE`; Paperless triggers, ACL publishes |
| `src/documents/tasks.py:310-341`; `bulk_update_documents` | IDs, signals and batch re-read/upsert | No search result; batch errors can propagate; LLM update is separate | Batch of root `UPSERT` events; Paperless/ACL |
| `src/documents/tasks.py:345-466`; `update_document_content_maybe_archive_file` | Re-OCR document ID; write updated content, then upsert | Outer task catches and logs exceptions; LLM index has separate call | Root `UPSERT` with effective OCR text; Paperless/ACL |
| `src/documents/tasks.py:728-756`; `apply_ai_suggestions` | Successful AI suggestion changes a document and queues `index_document` | No ordinary-index write if suggestions are not applied; task scheduling may fail | Root `UPSERT`; Paperless/ACL |
| `src/documents/views.py:1284-1325`; `DocumentViewSet.update` | Updated root document and possible version content, upsert | Document response; single-write lock fallback; other errors propagate | Root `UPSERT`; Paperless/ACL |
| `src/documents/views.py:1353-1358`; `DocumentViewSet.destroy` | Document ID, remove before deletion | Delete response; single-write lock fallback; deletion can fail independently | Root `DELETE` after authoritative change; Paperless/ACL |
| `src/documents/views.py:1849-1954`; `DocumentViewSet.notes` | Added/deleted note, upsert document | Notes response; add path catches exceptions; permission/validation errors possible | Root `UPSERT` with current notes; Paperless/ACL |
| `src/documents/views.py:2260-2285`; `DocumentViewSet.delete_version` | Remove version ID, delete version, upsert root | Response or permission/validation error; single-write fallback | Root `UPSERT` with recalculated effective content; cleanup of historical version entries during migration is separate |
| `src/documents/views.py:5580-5620`; trash action `post` | Restore root IDs and batch upsert | Response or validation/permission error; batch failure can propagate | Batch root `UPSERT`; Paperless/ACL |
| `src/documents/bulk_edit.py:119-361,421-444`; `set_correspondent`, `set_storage_path`, `set_document_type`, `add_tag`, `remove_tag`, `modify_tags`, `modify_custom_fields`, `set_permissions` | Metadata, tags, custom fields, permissions and IDs; queue bulk task | `OK` or caller/task error; eventual task batch can fail | Paperless/ACL: independent root `UPSERT` events with higher revisions for changed projected metadata or content. Permission-only changes with no projected field change need no Search event or revision; mixed changes require `UPSERT` when any projected field changes (including `modified`). Paperless always checks current authorization. |
| `src/documents/bulk_edit.py:370-402`; `delete` | Root and version IDs; delete records then batch remove | Exceptions are logged and the function returns `OK` | Batch root `DELETE`; Paperless/ACL |
| `src/documents/bulk_edit.py:632-731`; `merge_as_versions` | Source IDs become versions; batch remove sources and queue root update | Lock exhaustion queues individual removes; other failures propagate | Source root `DELETE` and target root `UPSERT`; Paperless/ACL |
| `src/documents/admin.py:102-120`; `delete_queryset`, `delete_model`, `save_model` | Objects/queryset; batch delete, single delete or upsert | No search result; batch errors propagate, single-write fallback applies | Batch/single `DELETE` or `UPSERT`; Paperless/ACL |
| `src/documents/management/commands/document_index.py:61-101`; `Command.handle` | `reindex`/`optimize`; queryset and rebuild options | Rebuild can fail; optimize is a no-op | Rebuild/reconcile via authoritative root snapshots; Paperless initiates, Search owns projection |
| `src/documents/views.py:4172-4187`; `StoragePathViewSet.destroy`; `src/documents/tasks.py:650-695`; `update_document_parent_tags` | Affected document IDs schedule bulk updates | Task scheduling or later batch can fail | Batch `UPSERT`; Paperless/ACL |

## Reads and operational access

| File and line; caller | Legacy operation and inputs | Output / error behavior | Proposed operation and migration responsibility |
| --- | --- | --- | --- |
| `src/documents/views.py:2530-2649`; `UnifiedSearchViewSet.list` | `text`, `title_search`, `query`, user, ordering, page | Ordered IDs, Paperless intersection, page hits/highlights and authorized count; query errors are 400 (`:2729`) | `SearchCandidates`, optionally `GetHighlights`; ACL maps, Paperless authorizes and pages |
| `src/documents/views.py:2651-2676`; `run_more_like_this`; `:329-345`, `_get_more_like_id` | Seed ID and user; similarity | Ordered IDs excluding seed; missing/unauthorized seed returns 403; backend panic path returns empty (`search/_backend.py:995-1057`) | `SearchCandidates` mode `MORE_LIKE`; Paperless checks seed and candidates |
| `src/documents/views.py:2847-2898,2900-2940`; `DocumentSelectionMixin` | Search mode/query or seed plus user, bulk selection filters | IDs intersected with permitted root queryset; query errors mapped to validation errors | `SearchCandidates` with full traversal; Paperless resolves selection |
| `src/documents/views.py:3676-3696`; `SearchAutoCompleteView.get` | Prefix, limit and user | Words; missing term/nonpositive limit 400; index-side permission filter (`search/_backend.py:948-993`) | `SuggestTerms` with authorization-safe verification; Paperless/ACL |
| `src/documents/views.py:3738-3784`; `GlobalSearchView.get` | Text, user, bounded limit; optional `db_only` | Document previews after permitted-ID lookup; invalid length 400; `db_only` uses ORM | `SearchCandidates` mode `TEXT` for index path; Paperless authorizes |
| `src/documents/views.py:5392-5402`; `SystemStatusView.get` | Opens backend and checks index status | Status or caught error; diagnostic, not a search query | Service health/operational status in later integration; no query-contract operation |

The main list validates at most one mode and caps textual inputs at 4096 characters (`src/documents/views.py:291-325,2519-2551`). Backend IDs are candidates: Paperless intersects them with filtered root documents before pagination (`views.py:1208-1216,2581-2605,2618-2649`). Search results include score, rank and highlights (`src/documents/search/_backend.py:99-105`; `src/documents/serialisers.py:1345-1379`).
