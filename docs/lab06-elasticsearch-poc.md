# Laboratory 6: Elasticsearch proof of concept

Search Service PoC that indexes 80 deterministic documents in Elasticsearch and serves
`GET /search` and `GET /suggest` as published in
`analysis-artifacts/labs/lab06-search-api.openapi.yaml`.

## Architecture

```text
HTTP client
   |
SearchController                         src/SearchService.Api
   |  ISearchQueryApplication            src/SearchService.Application/Queries
   |  ITextEmbeddingProvider
ElasticsearchSearchApplication           src/SearchService.Infrastructure/Elasticsearch
OllamaEmbeddingProvider
ElasticsearchIndexBootstrapper
   |                  |
Elasticsearch 8.19.0  Ollama 0.40.12 (model all-minilm)
```

| Component | Responsibility |
| --- | --- |
| `SearchController` | Validates the HTTP contract, maps parameters to `SearchQuery`, maps results and failures to the published responses. It knows nothing about Elasticsearch. |
| `ISearchQueryApplication`, `SearchQuery`, `SearchPage` | Application contracts. Engine neutral, so the second PoC can implement the same interface. |
| `ElasticsearchSearchApplication` | Translates a `SearchQuery` into Elasticsearch query DSL and parses the response. |
| `ITextEmbeddingProvider` / `OllamaEmbeddingProvider` | Turns text into 384 dimension vectors through Ollama `POST /api/embed`. |
| `ElasticsearchIndexDefinition` | Index mapping. |
| `ElasticsearchIndexBootstrapper` | Recreates the index and bulk indexes documents with their embeddings (`--seed-elasticsearch`). |
| `SearchProjectionFixture` | The 80 deterministic documents. |

## Authorization boundary

Search Service returns **candidates**: document ids, scores, ranks and highlights. It never evaluates
Django or Paperless permissions. The ACL and the monolith apply per document authorization to the
candidates afterwards. Consequences to design for in the ACL:

- Filtering candidates after the page was built can return fewer than `pageSize` items and makes
  `totalHits` an upper bound for the caller, not an exact count.
- `GET /suggest` returns raw titles, tags and correspondents with no document id, so the ACL cannot
  filter them per document. In production the suggestion index needs permission aware contexts
  (for example completion contexts by owner or group) or suggestions must be restricted to values the
  caller can already see. The PoC does not solve this.

## Run it

Prerequisites: Docker Desktop, .NET SDK from `global.json`, bash with `curl` and Python (for the evidence script).

```bash
# 1. Elasticsearch 8.19.0 and Ollama 0.40.12 with pinned versions
docker compose -f docker-compose.elasticsearch.yml up -d elasticsearch ollama

# 2. Download the embedding model into the ollama-data volume (about 46 MB)
docker compose -f docker-compose.elasticsearch.yml run --rm ollama-model

# 3. Create the index and index the 80 documents (needs both services)
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/SearchService.Api --no-launch-profile -- --seed-elasticsearch

# 4. Start the API
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://localhost:8080 dotnet run --project src/SearchService.Api --no-launch-profile

# 5. Run the evidence checks (writes docs/lab06-evidence/)
bash scripts/lab06-elasticsearch-evidence.sh
```

Configuration (`appsettings.Development.json`, overridable with environment variables such as
`Elasticsearch__Url`, `Ollama__Model`):

| Key | Default |
| --- | --- |
| `Elasticsearch:Url` | `http://localhost:9200` |
| `Elasticsearch:IndexName` | `paperless-search-lab06` |
| `Ollama:Url` | `http://localhost:11434` |
| `Ollama:Model` | `all-minilm` |

Security is disabled in the compose file (`xpack.security.enabled=false`) because this is a local PoC.

## Index mapping

`dynamic: false`, one shard. Fields: `documentId`, `tags`, `correspondent`, `documentType` (`keyword`),
`title`, `content` (`text`, standard analyzer), `createdAt` (`date`), `titleSuggest`, `tagSuggest`,
`correspondentSuggest` (`completion`), `embedding` (`dense_vector`, 384 dims, cosine, indexed for kNN).

## Requests sent to Elasticsearch

All search requests are `POST /paperless-search-lab06/_search`. The shapes below are built by
`ElasticsearchSearchApplication` and pinned by `ElasticsearchSearchApplicationTests`.

Common envelope: `from = (page - 1) * pageSize`, `size = pageSize`, `track_total_hits: true`, optional
`highlight.fields.{title,content}`, and for `ordering=createdDescending`:
`sort: [{createdAt: desc}]` with `track_scores: true` so scores are still returned.

Filters (`query.bool.filter`, combined with AND): `terms` on `tags` (several tags are OR),
`term` on `correspondent` and `documentType`, `range` on `createdAt` (`gte`/`lte`).

| Mode | Query |
| --- | --- |
| `fulltext` | `bool.must: [multi_match {query, fields: [title^3, content], type: best_fields}]` |
| `phrase` | the same `multi_match` with `type: phrase` |
| `semantic` | `bool.must: [knn {field: embedding, query_vector: [384 floats], k, num_candidates, filter}]` |
| `hybrid` | `bool.should: [multi_match best_fields, knn {...}]`, `minimum_should_match: 1` |

kNN details: `k = max(page * pageSize, 10)`, `num_candidates = max(100, k)` (Elasticsearch requires
`num_candidates >= k`). The filters are repeated inside `knn.filter` so they narrow the candidates
**before** the top k cut. With the filters only in the outer `bool.filter`, semantic search with
`tag=finance` returned 0 hits against the real index.

Suggest: `POST /paperless-search-lab06/_search` with
`suggest.suggestions {prefix, completion {field: titleSuggest|tagSuggest|correspondentSuggest, size: limit, skip_duplicates: true}}`.

Seed: `DELETE /paperless-search-lab06`, `PUT /paperless-search-lab06` (mapping above), then one
`POST /paperless-search-lab06/_bulk?refresh=wait_for` with 80 index actions.

## Embeddings

1. Indexing: for each document the bootstrapper sends `"{title}\n{content}"` to Ollama in one
   `POST /api/embed` call (`{"model": "all-minilm", "input": [...80 strings]}`). Ollama returns one vector per input.
2. Validation: the provider rejects a response whose vector count differs from the input count or
   whose dimension is not 384.
3. Storage: each vector is stored in the document field `embedding` (`dense_vector`, cosine similarity,
   quantized `int8_hnsw` index that Elasticsearch 8.19 builds by default). The seed command writes them in the same bulk request as the text fields.
4. Query time: for `semantic` and `hybrid` the query text is embedded with the same model and sent
   as `query_vector`. If Ollama cannot be reached the API answers `503 embedding_provider_unavailable`.
   If Elasticsearch cannot be reached or answers with an error status, `/search` and `/suggest` answer
   `503 search_engine_unavailable`.
   `fulltext`, `phrase` and `suggest` do not need Ollama.

Model: `all-minilm` (sentence-transformers all-MiniLM-L6-v2, 384 dimensions), obtained with
`ollama pull all-minilm`, which the `ollama-model` compose service runs. The evidence report records
the model digest that was used.

## Tests

| Layer | Where | What it proves |
| --- | --- | --- |
| Unit | `tests/SearchService.Api.Tests/SearchEndpointsTests.cs` | HTTP parameter mapping, validation limits, problem body `{code, message}`, 503 mapping for embedding provider and search engine outages |
| Unit | `.../ElasticsearchSearchApplicationTests.cs` | Query DSL for every mode, filters inside kNN, `num_candidates >= k`, `track_scores`, refresh on seed, Ollama failure mapping |
| Unit | `.../ElasticsearchPoCAssetsTests.cs` | 80 unique fixture documents, index mapping, compose images pinned |
| Contract | `tests/SearchService.Contract.Tests` | v1 JSON schemas and examples |
| Containers | `scripts/lab06-elasticsearch-evidence.sh` | 33 checks against real Elasticsearch and Ollama, see `docs/lab06-evidence/evidence-report.md` |
| Containers | `scripts/lab06-elasticsearch-idempotency.sh` | External versioning with `documentVersion`: duplicates and stale events answer 409, a versioned delete is not undone by a stale upsert, a repeated bulk keeps 80 documents. Output in `docs/lab06-evidence/idempotency-versioning.txt`. The C# PoC does not send versions yet, so this proves the Elasticsearch mechanism, not the service code. |

Unit tests use fake HTTP handlers. They do not prove Elasticsearch or Ollama behavior. Only the
evidence script does.

## Known limitations

- `totalHits` for `semantic` and `hybrid` is bounded by `k`, not the number of relevant documents,
  because kNN returns its top k candidates. For example `semantic` with `pageSize=5` reports 10.
- Semantic search always returns the nearest neighbors, even when nothing is relevant. There is no
  similarity threshold in this PoC.
- `page * pageSize` is limited to 10000 (Elasticsearch `index.max_result_window`); larger values answer 400.
- Several `tag` values are combined with OR, matching documents that have any of them.
- The `501` response in the OpenAPI is kept in the controller but nothing in this PoC raises it.
- Text analysis uses the standard analyzer: no stemming, no language specific analysis.
- Single node, security disabled, index recreated by the seed command: not production settings.

Screenshots of the contract, responses, mapping, degradation and test runs are kept with the lab document in `analysis-artifacts/labs/images/lab06/`.
