# Document query compatibility

The reference implementation is Paperless-ngx at `98fcb95`, using Tantivy and the pinned `whoosh-compat==0.3`. Paths in the evidence below are relative to that repository. The [baseline](search-baseline.md) covers mode selection, versions, permissions, public pagination and the inventory of searchable fields. The [OpenAPI draft](../interfaces/search/search-api.v1.yaml) defines what crosses the service boundary.

## Simple input (TEXT and TITLE)

`src/documents/search/_query.py` and `_tokenizer.py` use the same simple analyzer for indexed values and query tokens. It splits on whitespace, retains punctuation inside chunks, filters long tokens, lowercases and applies ASCII folding (including ß → ss). The search path normalizes Unicode to NFC, which preserves distinctions such as half-width versus full-width kana. Contract length validation precedes any of these transformations.

| Input or condition | Legacy matching behavior |
| --- | --- |
| Partial word such as `sswo` | Matches inside `password`. The matcher escapes regex metacharacters. A field prefix, minus sign or wildcard in simple input does not invoke advanced grammar. |
| Several ordinary tokens | Every token must match, in any order and without adjacency. TEXT may satisfy one in the root title and another in effective content. TITLE requires all in the title. A tag-only match satisfies neither mode. |
| `invoice 6` or `6 invoice` | In the multi-token branch, a decimal token can start an indexed term or follow ASCII punctuation. It can match the start of `60` or the digit in `ref-6`, but not the final digit of `16`. A single-token search for `6` retains infix matching. |
| CJK input | An additional alternative extracts CJK runs from the raw input. TEXT uses the content bigram field for this alternative, TITLE the title bigram field. Latin text and field syntax do not enter this matcher. |
| Empty or whitespace-only text | Valid input at the contract boundary. With no searchable tokens or CJK alternative the simple matcher constructs an empty query. Omitting all search modes at the public Paperless API instead selects ordinary listing. |

Legacy assertions for substrings, numeric token order, title/content splits, special letters and CJK field isolation are in `src/documents/tests/search/test_backend.py`. Canonically equivalent Unicode input is covered in `test_unicode_normalization.py` in the same directory.

## Structured input (ADVANCED)

`parse_user_query` in `_query.py` parses with the language-specific field registry, field boosts and timezone before emitting an engine query. The five unqualified fields are **title, content, correspondent, document_type and tag**. Explicit field names and aliases come from `src/documents/search/_fields.py`, including `type` for `document_type` and `path` for `storage_path`. Notes, custom fields, original filename and checksum are available through fielded queries.

| Construct | Behavior supported by legacy source or tests |
| --- | --- |
| Boolean groups and negation | Parentheses scope the expression. `invoice NOT secret` excludes a secret invoice. In `invoice -secret`, analysis can turn the second word into a required term. Negation inside an OR branch constrains that branch. |
| Quoted phrases | Exact phrase matching needs positions in the same field and in order. A document containing “quick brown fox” matches that phrase and fails “brown quick fox”. Do not implement phrases by simply requiring all words. |
| Terms and patterns | Text analysis depends on search language. Patterns have a field-specific normalizer. A trailing star is a prefix pattern; e.g. `checksum:9F86D081*` can match a lowercase checksum while an uppercase exact term or a bare partial checksum fails. Bracket classes can participate in patterns such as `title:202[0-1]*`. Numeric/date wildcard diagnostics differ from text matching. |
| Numbers and time | `asn`, `page_count` and `num_notes` accept unsigned values and ranges such as `asn:[50 to 150]`. `created` is date-only; `added` and `modified` are timestamps. Calendar spans, relative expressions and bounds depend on parsing context. `added:today` spans a day; `added:now` denotes an instant. Standalone timestamps and range bounds have different quoting rules. |
| Tags and structured metadata | `tag:bills,unpaid` requires both tags. Notes expose `notes.user` and `notes.note`; custom fields expose `custom_fields.name` and `custom_fields.value`. The default subpaths are note text and custom-field value respectively. Test name/value and author/text predicates on distinct entries before choosing a nested or flattened mapping. |
| CJK expansion | Eligible terms and phrases gain an alternative on the companion field within the original Boolean tree, including exclusions. Each run requires its bigrams; a single character supplies no bigram. The phrase alternative requires all runs but cannot enforce adjacency on bigrams sharing a position. |
| Optional fuzzy matching | With advanced fuzzy search enabled, eligible positive terms gain prefix fuzzy alternatives at edit distance one. Single-character and CJK words are excluded. A term's analyzed words are alternatives; a phrase requires every eligible word on its fuzzy side. Negated leaves receive no fuzzy expansion. The widened tree controls membership; exact matches contribute separate scoring. |
| Diagnostics | A bad number or date carries a field-specific diagnostic. Multiple parser issues are collected before emission. A construct that parses can still fail at emission, for example a text range. Preserve the distinction between invalid input and an internal registry or engine fault. |

Evidence under `src/documents/tests/search/` includes `test_documented_syntax.py` (matched IDs and negative examples), `test_date_keyword_timezone.py`, `test_pattern_normalizer.py`, `test_query_negation.py`, `test_cjk_leaf_rewrite.py`, `test_fuzzy_scoring.py`, `test_json_field_prefixes.py` and `test_error_routing.py`.

### Parser observations

These are direct parser observations at the reference revision. They characterize AST grouping and diagnostics independently of index execution. To reproduce, call `whoosh_compat.parse` with `get_field_registry("")` from `documents.search._registry`, `default_fields=["title"]` and UTC.

| Input | Observed parse |
| --- | --- |
| `title:a OR title:b AND title:c` | `a OR (b AND c)` |
| `title:a title:b OR title:c` | `a AND (b OR c)`. Implicit conjunction groups differently from explicit AND in mixed expressions. |
| Empty string | `Nothing`, without diagnostics |
| `foo:bar` | Unrecognized prefix retained in a default-field term |
| `asn:x created:bad` | Two diagnostics in order, `BAD_NUMBER` and `BAD_DATE` |

### Application grammar and differential evidence

Paperless documents the public language in `docs/usage.md` under “Combining terms”, “Wildcards” and “Searching by date”. The reference checkout is `98fcb95264601dec3e1441592411eff50abcedb5`. Its backend applies NFC and passes Django's current timezone to the parser. The differential oracle uses the installed `whoosh-compat 0.3.0`, the real Paperless registry with the empty language setting, the five production default fields and the production title boost of 2. The boost belongs to an unqualified title alternative. An explicitly fielded title has unit weight unless the query supplies a boost.

The [advanced fixture](../../tests/SearchService.Api.Tests/Search/Fixtures/advanced-query.jsonl) records each synthetic query, reference instant, IANA zone and expected semantic tree or ordered diagnostic classes. Most rows observe parsing. Rows marked `emit` also exercise the reference emitter against the in-memory schema to distinguish a supported parse from an unsupported operation. The C# tests expand implicit field choices and flatten associative groups for comparison. They retain field, boost, operand order, polarity, phrase slop, bound precision and inclusivity. From the Search Service root, the following commands verify both sides.

```sh
PYTHONPATH=../paperless-ngx/src ../paperless-ngx/.venv/bin/python tools/check-advanced-legacy.py
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~Advanced
```

After reviewing a change to the input corpus, the same oracle with `--refresh` regenerates expectations from Paperless. The ordinary command is read-only. This comparison covers the recorded inputs and does not establish engine membership, ranking or equivalence across the entire Whoosh language.

| Construct | Application interpretation and reference examples |
| --- | --- |
| Boolean order | Uppercase operators have lexical boundaries. Binary AND and OR need whitespace on both sides. Explicit AND binds above OR. Both bind above adjacency. Consequently `a OR b AND c` groups as `a OR (b AND c)`, `a OR b c` as `(a OR b) AND c` and `a b OR c` as `a AND (b OR c)`. Lowercase words and a leading minus reach the analyzer as term text. |
| Group and quote recovery | Paired parentheses and field-scoped groups retain inner explicit fields. Unmatched opening parentheses are flattened and excess closers ignored. An unmatched double quote can become literal term text. Backslash is ordinary text here. Double quotes create a phrase with default slop 1 or an explicit positive `~N`. Single quotes preserve a term, including commas on the tag field. |
| Incidental syntax | The installed parser also recognizes ANDNOT, ANDMAYBE, REQUIRE and numeric boosts. Application retains the two operands in order and the boost spelling. Increment 5 needs the distinction between a filter-only, optional, negative or scored operand. Paperless's user-facing syntax table does not promise scoring behavior for these operators. |
| Field resolution | `type` and `path` resolve to their canonical logical names. Bare `notes` and `custom_fields` select note text and custom-field value. `unknown:value` remains default-field text. `*:*` matches all, while a bare `*` applies existence to the default-field choices. A temporal field uses `[TO]` for existence. `created:*` produces a date diagnostic. The reference AST accepts `notes.user:*`, but the reference emitter reports a registry configuration error for its non-fast subpath. Mapping capability still requires US-033. |
| Integers | Values and bounds have unsigned 64-bit precision. `+１_２` is 12. Negative nonzero integers, fractions, overflow and `>2` produce a number diagnostic. A pattern on a numeric field has a pattern diagnostic. `asn:4294967296` is valid and cannot match the v1 projection. The ASN ceiling is 4294967295. Page count and note count have a signed 64-bit maximum. Original range values are retained even when the interval has no possible projected value. |
| Range syntax | TO is case-insensitive. Braces mark exclusive bounds. A missing numeric bound is represented by an absent token. `asn:[TO 5]` is open, whereas a space before TO in `asn:[ TO 5]` creates an empty numeric spelling and fails. A literal star in a numeric or date bound is invalid. A surviving text range fails operation validation after parse-time issues have been considered. |
| Patterns | Prefix and glob leaves preserve NFC text, including case and original class spelling. A glob exposes literal runs, stars, question marks and bracket classes. An unmatched opening bracket in a glob is literal. An unquoted standalone ASCII range such as `title:20[1-9]` is diagnosed. Reversed class ranges can parse. The normalizer and execution semantics determine membership. |
| Errors | `asn:x created:bad` produces `InvalidNumber(asn)` then `InvalidDate(created)`. Issues carry a class, logical field when available, and a UTF-16 span into the original request. They contain no user-supplied value or backend message. A structural depth issue is distinct from exceeding the canonical Unicode-scalar length limit. |

**Time interpretation.** Each parse receives one reference instant and a timezone. Calendar bounds on `created` describe UTC-midnight calendar dates. Timestamp bounds resolve each wall-clock boundary separately in the supplied zone. With the reference instant on 10 March 2024 in New York, `added:today` is the half-open UTC interval from 05:00 on March 10 to 04:00 on March 11. On November 3 the corresponding interval lasts 25 hours. Local ambiguous times choose the first occurrence and nonexistent wall times use the offset before the transition. A quoted timestamp with a trailing Z uses UTC. Second precision denotes a one-second span, six fractional digits denote an instant, and `now` resolves once. Partial calendar range bounds can expand to whole periods even with braces. Exact bounds retain their inclusive or exclusive flag.

The corpus covers the documented English day, month, year and previous-period keywords, next/last weekdays, named calendar dates, quoted standalone timestamps, compact numeric timestamps and relative offsets in ranges. Bare colon-bearing ISO timestamps are rejected. Explicit numeric RFC 3339 offsets in ADVANCED timestamp expressions are also rejected by the pinned legacy parser; a trailing `Z` is accepted as UTC. Offsets on indexed SearchDocument timestamps are normalized separately by the exact v3 epoch-microsecond projection. Double quotes inside bracketed date ranges remain part of the bound and produce a date diagnostic. Single quotes can delimit a bound. Further differential coverage is needed for the full incidental English date grammar, uncommon separator combinations and historical timezone offsets with second precision. .NET timezone data and Python zoneinfo can differ for historical instants.

**Current Search Service execution coverage (US-035 increment 8A/8B).** This matrix describes the implementation and evidence in the current branch; it is not a claim of full equivalence with every Whoosh/Tantivy configuration.

| Construct | Search Service status | Evidence and limits |
| --- | --- | --- |
| Boolean AND, OR, NOT, grouping, and implicit conjunction | Supported | Translator preserves parser tree/operator roles. Live fixtures exercise AND/NOT, OR, and grouped expressions with implicit conjunction on Elasticsearch 8.19 and OpenSearch 2.19. |
| Field terms, default fields, aliases, and boosts | Supported | Uses mapped fields and analyzers; unqualified title keeps boost 2 and explicit fields use unit boost unless weighted. Live fixture membership is verified. Provider relevance scores are not asserted as identical or returned by the candidate response. |
| Quoted phrases and slop | Supported | Emits `match_phrase` with the mapped analyzer and requested slop. Live exact phrase membership is verified; equivalent ranking is not guaranteed. |
| Prefix, wildcard, and bracket classes | Supported for configured stemming languages | Bounded prefix/regexp queries use a 10,000 determinized-state limit. For text fields, each normalized literal run is matched in both its raw folded and engine-derived Snowball-stemmed form, following the pinned Paperless normalizer; keyword fields remain unstemmed. Unit tests cover English prefix/glob expansion and bracket classes, and disposable live tests verify `title:copy*` with English on Elasticsearch 8.19 and OpenSearch 2.19. This is representative evidence, not exhaustive parity for every language and pattern. The runtime needs permission to call the read alias's `_analyze` endpoint; failures are controlled dependency errors and never silently use the unstemmed query. |
| Numeric terms, ranges, and existence | Supported | Exact unsigned parsing/ranges are translated to physical numeric fields and tested. |
| Created dates and added/modified timestamps | Supported with context | Date queries require trusted temporal context. `created` uses calendar/date ranges; `added` and `modified` use exact signed epoch-microsecond fields, including inclusive/exclusive conversion. Created-day and added-instant membership are tested live; approved timestamp sorts have separate cross-provider continuation tests. |
| Relative dates and reference timezone | Supported when trusted context is supplied | The parser resolves the query once; cursor continuation restores its original instant and zone. Live fixtures use a fixed UTC context; broad daylight-saving and historical-zone differential verification remains outstanding. |
| Notes and custom fields | Supported | Nested predicates sharing a path are grouped within one nested query, preserving same-entry correlation. Live positive and cross-entry negative fixtures pass on both providers. Canonical custom fields are queried under the physical `customFields` path. |
| CJK | Supported for unfielded default-field terms/phrases | CJK alternatives are scoped to the five default fields and stay inside their Boolean position. Explicit fielded terms do not get a CJK alternative, matching the reference rewrite. Unfielded CJK membership is live-tested; phrase, single-character and broad Unicode-block parity still need reference differential evidence. |
| Optional fuzzy matching and threshold scoring | Explicitly out of scope for US-035 | The default Paperless configuration disables fuzzy matching. Deployments that set `ADVANCED_FUZZY_SEARCH_THRESHOLD` and expect fuzzy membership/threshold scoring are not supported by this story; no fuzzy capability is implemented or claimed. The technical agreement requires configured stemming but does not require the optional fuzzy-enabled configuration. The generic fuzzy wording in the proposed contract-design draft should be treated as unresolved draft text, not an approved US-035 acceptance criterion. |
| Tombstones, root identity, cursor and counts | Supported | Candidate execution retains the root-document query filter and existing PIT/search-after cursor path. Live tests verify advanced continuation and current deleted-marker behavior. |

The official differential oracles were run against an isolated source copy of Paperless commit `98fcb95264601dec3e1441592411eff50abcedb5`, using the existing environment with `whoosh-compat==0.3.0`; the adjacent developer checkout was not changed. The advanced oracle verified 177 cases, and the simple oracle verified 6 projections and 19 membership cases. These checks cover the captured corpus, not full differential equivalence over every query, language or engine configuration. Separate disposable live tests verified representative execution on Elasticsearch 8.19 and OpenSearch 2.19.

Invalid queries continue to produce typed issues when required temporal context is supplied. A parsed expression unsupported by the configured mapping/analyzer fails closed with capability unavailable; it is never replaced with `match_all`.

The parser validates the 4096-scalar envelope, processes groups and operators iteratively, indexes range delimiters and observes cancellation during scanning, reduction and semantic traversal. The reference parser's structural limit applies at the 200th nested opening parenthesis or the 200th non-merging infix operator within one group. Ordinary adjacent terms and AND/OR chains have no separate count cap. Component tests include supplementary scalars, repeated patterns, long chains, ordered independent errors and a bounded deterministic malformed-input sample.

## Candidate order and outstanding experiments

Legacy relevance includes field boosts and optional fuzzy scoring. Paperless handles some explicit text orderings using ORM collation. The candidate API requests relevance or a supported explicit sort, with ascending numeric root ID as final tie-breaker. Candidate rank and count precede authorization. Search Service preserves the title boost and weighted query clauses, but provider relevance is not guaranteed to match Paperless. Fuzzy-enabled configurations and their threshold scoring are explicitly outside agreed US-035 scope as noted in the matrix. See `src/documents/search/_backend.py` and `src/documents/views.py` for the legacy division of ordering responsibilities.

## Simple-query evidence

At Paperless revision `98fcb95`, the simple analyzer accepts chunks below 129 **UTF-8 bytes** after NFC and before lowercase and folding. The reference matcher retains U+001C inside a chunk, expands İ to i plus combining dot, and leaves half-width kana distinct. The CJK query parser puts each run's bigrams at position zero. It combines the runs as alternatives and drops single-character runs from that branch. The ordinary token branch still participates.

The [six canonical projections and 19 membership cases](../../tests/SearchService.Api.Tests/Search/Fixtures/simple-search.json) were checked against Paperless's simple matcher in an in-memory Tantivy index. TEXT `invoice` matched roots 2 and 10, while TITLE matched only 2. TEXT `missing 東京/大阪` matched 2, 100 and 200 via the CJK alternative. The fixture is also exercised against disposable Elasticsearch 8.19 and OpenSearch 2.19 generations by `CandidateSearchLiveIntegrationTests`; this is representative provider evidence, not exhaustive differential equivalence. From the service repository, reproduce the oracle schema and membership checks with the pinned Paperless environment:

```sh
PYTHONPATH=../paperless-ngx/src ../paperless-ngx/.venv/bin/python tools/check-simple-legacy.py
```

Application validates the original text, then compiles TEXT and TITLE into required literal predicates and alternative CJK runs. Character mappings for lowercase and ASCII folding, decimal membership and CJK script membership are derived from the reference environment by `tools/generate-simple-unicode.py`. NFC uses the installed .NET globalization data. Changes of Unicode or analyzer version need differential verification.

To regenerate the C# tables, use the checked-out Paperless Python environment with its pinned dependencies, Git, and a clean tracked `src/documents/search` directory. From the Search Service root:

```sh
PYTHONPATH=../paperless-ngx/src ../paperless-ngx/.venv/bin/python tools/generate-simple-unicode.py
```

The header records the revision of the imported source, Python and Unicode database versions, regex package version, and Tantivy binding and runtime versions. Review both the header and the mapping diff when updating the reference.

Component tests verify a shared query fragment for both target providers. Each ordinary token uses a bounded Lucene regexp on `title_simple` (boost 2) or, for TEXT, `content_simple`. All ordinary tokens are required. Each CJK run requires its bigram terms on one logical field, `content_cjk` for TEXT or `title_cjk` for TITLE. This translation relies on profile C indexing the grams of the one root field with equivalent membership to the legacy co-positioned terms.

Disposable real-provider checks cover representative simple-query membership, CJK queries, advanced expressions and candidate snapshot traversal on both providers. Broader limits still require operational characterization: inspect field analysis for UTF-8 length boundaries, punctuation and split runs, and measure leading-infix cost, expensive-query policy and Boolean clause limits with representative production-shaped data. A determinization cap bounds automaton construction, not the number of indexed terms scanned. Exact relevance parity is not claimed.

The reference decimal boundary includes U+0020 (space) and ASCII punctuation in the ranges 0020–002F, 003A–0040, 005B–0060 and 007B–007E. Space usually separates chunks during tokenization. Keep the complete class when matching indexed terms. At the 4096-scalar contract limit, a single run of supplementary CJK characters produces 4095 bigram predicates, including repeats. A maximum-length sequence of repeated ordinary tokens can likewise exceed a provider's Boolean clause budget. Verify these cases with both providers before selecting an execution strategy that could affect scoring.

### Reproduce the provider batch

From the Search Service root, run the fixture test with an absolute output path. It compiles and translates each case in fixture order and requests enough hits for all fixture documents. Without the environment variable, this test exercises the same cases in memory.

```sh
SIMPLE_MSEARCH_OUTPUT=/tmp/simple.ndjson dotnet test SearchService.slnx -c Release --no-restore \
  --filter 'FullyQualifiedName=SearchService.Api.Tests.Search.SimpleFixtureTests.TranslateFixtureBatch'
```

For each provider, given a disposable, populated fixture index and its saved JSON response to this batch, check membership with:

```sh
python3 tools/check-simple-msearch.py /tmp/elasticsearch-response.json
python3 tools/check-simple-msearch.py /tmp/opensearch-response.json
```

The checker requires a complete, successful response for every case and compares root IDs without imposing ranking. Batch generation alone verifies compilation and serialization.
