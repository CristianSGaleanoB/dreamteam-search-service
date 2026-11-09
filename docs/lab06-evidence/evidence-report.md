# Laboratory 6 Elasticsearch PoC evidence

- Generated: 2026-11-09T00:17:07Z
- Elasticsearch: 8.19.0
- Ollama: 0.40.12
- Embedding models available: all-minilm:latest (1b226e2802db)
- Index: `paperless-search-lab06` with 80 documents
- Search Service: `http://localhost:8080`

Document ids map to fixture categories by `id % 8`: 1 finance, 2 legal, 3 property, 4 health, 5 tax, 6 projects, 7 insurance, 0 utilities.

| # | Case | Request | HTTP | Result |
| --- | --- | --- | --- | --- |
| 1 | fulltext-with-highlights | `GET /search?q=expense+report&highlight=true&pageSize=20` | 200 | PASS |
| 2 | phrase-matches-in-order | `GET /search?q=expense+report&mode=phrase` | 200 | PASS |
| 3 | phrase-rejects-reversed-order | `GET /search?q=report+expense&mode=phrase` | 200 | PASS |
| 4 | fulltext-ignores-word-order | `GET /search?q=report+expense` | 200 | PASS |
| 5 | content-highlight | `GET /search?q=reimbursement&highlight=true&pageSize=3` | 200 | PASS |
| 6 | no-highlight-by-default | `GET /search?q=reimbursement&pageSize=3` | 200 | PASS |
| 7 | filter-tag | `GET /search?q=agreement&tag=legal&pageSize=20` | 200 | PASS |
| 8 | filter-several-tags-are-or | `GET /search?q=document&tag=finance&tag=legal&pageSize=50` | 200 | PASS |
| 9 | filter-correspondent | `GET /search?q=policy&correspondent=Stark+Insurance&pageSize=20` | 200 | PASS |
| 10 | filter-document-type | `GET /search?q=tax&documentType=form&pageSize=20` | 200 | PASS |
| 11 | filters-combine-with-and | `GET /search?q=document&tag=finance&correspondent=Globex+Ltd` | 200 | PASS |
| 12 | filters-combined-match | `GET /search?q=document&tag=insurance&correspondent=Stark+Insurance&documentType=policy&pageSize=50` | 200 | PASS |
| 13 | filter-created-range | `GET /search?q=document&createdAfter=2026-02-01T00:00:00Z&createdBefore=2026-02-10T23:59:59Z&ordering=createdDescending&pageSize=20` | 200 | PASS |
| 14 | pagination-page-1 | `GET /search?q=document&ordering=createdDescending&page=1&pageSize=10` | 200 | PASS |
| 15 | pagination-page-2 | `GET /search?q=document&ordering=createdDescending&page=2&pageSize=10` | 200 | PASS |
| 16 | pagination-past-the-end | `GET /search?q=document&ordering=createdDescending&page=9&pageSize=10` | 200 | PASS |
| 17 | ordering-keeps-scores | `GET /search?q=expense&ordering=createdDescending&pageSize=3` | 200 | PASS |
| 18 | lexical-search-misses-paraphrase | `GET /search?q=reimburse+my+doctor+visit&mode=fulltext` | 200 | PASS |
| 19 | semantic-finds-paraphrase-health | `GET /search?q=reimburse+my+doctor+visit&mode=semantic&pageSize=5` | 200 | PASS |
| 20 | semantic-finds-paraphrase-utilities | `GET /search?q=pay+for+electricity+usage&mode=semantic&pageSize=5` | 200 | PASS |
| 21 | semantic-finds-paraphrase-legal | `GET /search?q=signed+work+contract+terms&mode=semantic&pageSize=5` | 200 | PASS |
| 22 | hybrid-finds-paraphrase-health | `GET /search?q=reimburse+my+doctor+visit&mode=hybrid&pageSize=5` | 200 | PASS |
| 23 | hybrid-keeps-lexical-matches | `GET /search?q=expense+report&mode=hybrid&pageSize=10&highlight=true` | 200 | PASS |
| 24 | semantic-filter-applies-before-top-k | `GET /search?q=budget+approval&mode=semantic&tag=finance&pageSize=5` | 200 | PASS |
| 25 | semantic-deep-page-is-accepted | `GET /search?q=tax&mode=semantic&page=3&pageSize=100` | 200 | PASS |
| 26 | suggest-title | `GET /suggest?q=exp&field=title&limit=3` | 200 | PASS |
| 27 | suggest-tag | `GET /suggest?q=fin&field=tag` | 200 | PASS |
| 28 | suggest-correspondent | `GET /suggest?q=acm&field=correspondent` | 200 | PASS |
| 29 | suggest-is-case-insensitive | `GET /suggest?q=TAX&field=tag` | 200 | PASS |
| 30 | suggest-no-match | `GET /suggest?q=zzz&field=title` | 200 | PASS |
| 31 | error-unknown-mode | `GET /search?q=x&mode=nope` | 400 | PASS |
| 32 | error-page-beyond-result-window | `GET /search?q=x&page=101&pageSize=100` | 400 | PASS |
| 33 | error-unknown-suggest-field | `GET /suggest?q=x&field=nope` | 400 | PASS |

Checks: 33, failures: 0.
