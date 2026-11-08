#!/usr/bin/env bash
# Runs the Laboratory 6 Elasticsearch PoC queries against a running Search Service
# and writes the raw responses plus a pass/fail report.
#
# Prerequisites (see docs/lab06-elasticsearch-poc.md):
#   1. docker compose -f docker-compose.elasticsearch.yml up -d elasticsearch ollama
#   2. docker compose -f docker-compose.elasticsearch.yml run --rm ollama-model
#   3. dotnet run --project src/SearchService.Api -- --seed-elasticsearch
#   4. dotnet run --project src/SearchService.Api   (listening on SEARCH_BASE_URL)
#
# Usage: scripts/lab06-elasticsearch-evidence.sh [output-directory]
set -euo pipefail

BASE_URL="${SEARCH_BASE_URL:-http://localhost:8080}"
ES_URL="${ELASTICSEARCH_URL:-http://localhost:9200}"
OLLAMA_URL="${OLLAMA_URL:-http://localhost:11434}"
INDEX="${ELASTICSEARCH_INDEX:-paperless-search-lab06}"
OUT_DIR="${1:-docs/lab06-evidence}"
PY=""
for candidate in python3 python; do
  if command -v "$candidate" >/dev/null 2>&1 && "$candidate" -c 'import json' >/dev/null 2>&1; then
    PY="$candidate"
    break
  fi
done
if [ -z "$PY" ]; then
  echo "A working python3 or python interpreter is required." >&2
  exit 2
fi

mkdir -p "$OUT_DIR"
REPORT="$OUT_DIR/evidence-report.md"
FAILURES=0
COUNTER=0

es_version="$(curl -fsS "$ES_URL" | "$PY" -c "import sys,json; print(json.load(sys.stdin)['version']['number'])")"
ollama_version="$(curl -fsS "$OLLAMA_URL/api/version" | "$PY" -c "import sys,json; print(json.load(sys.stdin)['version'])")"
doc_count="$(curl -fsS "$ES_URL/$INDEX/_count" | "$PY" -c "import sys,json; print(json.load(sys.stdin)['count'])")"
model_digest="$(curl -fsS "$OLLAMA_URL/api/tags" | "$PY" -c "
import sys, json
models = json.load(sys.stdin)['models']
print(', '.join(m['name'] + ' (' + m['digest'][:12] + ')' for m in models))
")"

if [ "$doc_count" != "80" ]; then
  echo "Expected 80 indexed documents in '$INDEX' but found $doc_count. Run --seed-elasticsearch first." >&2
  exit 2
fi

{
  echo "# Laboratory 6 Elasticsearch PoC evidence"
  echo
  echo "- Generated: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "- Elasticsearch: $es_version"
  echo "- Ollama: $ollama_version"
  echo "- Embedding models available: $model_digest"
  echo "- Index: \`$INDEX\` with $doc_count documents"
  echo "- Search Service: \`$BASE_URL\`"
  echo
  echo "Document ids map to fixture categories by \`id % 8\`: 1 finance, 2 legal, 3 property, 4 health, 5 tax, 6 projects, 7 insurance, 0 utilities."
  echo
  echo "| # | Case | Request | HTTP | Result |"
  echo "| --- | --- | --- | --- | --- |"
} > "$REPORT"

# check <name> <path-and-query> <expected-http-status> <python-assertion over d (parsed body)>
check() {
  local name="$1" path="$2" expected_status="$3" assertion="$4"
  COUNTER=$((COUNTER + 1))
  local file
  file="$(printf '%s/%02d-%s.json' "$OUT_DIR" "$COUNTER" "$name")"

  local status
  status="$(curl -sS -o "$file" -w '%{http_code}' "$BASE_URL$path")"

  local result="PASS"
  if [ "$status" != "$expected_status" ]; then
    result="FAIL"
  elif ! "$PY" -c "
import json, sys
d = json.load(open(sys.argv[1]))
ids = [h['documentId'] for h in d.get('hits', [])]
cat = lambda i: int(i) % 8
assert $assertion
" "$file" 2>/dev/null; then
    result="FAIL"
  fi

  if [ "$result" = "FAIL" ]; then
    FAILURES=$((FAILURES + 1))
  fi
  echo "| $COUNTER | $name | \`GET $path\` | $status | $result |" >> "$REPORT"
  echo "$result  $name"
}

# Full-text, phrase and highlights.
check fulltext-with-highlights "/search?q=expense+report&highlight=true&pageSize=20" 200 \
  "d['totalHits']==10 and all(cat(i)==1 for i in ids) and all('<em>' in ''.join(h['highlights']['title']) for h in d['hits'])"
check phrase-matches-in-order "/search?q=expense+report&mode=phrase" 200 "d['totalHits']==10"
check phrase-rejects-reversed-order "/search?q=report+expense&mode=phrase" 200 "d['totalHits']==0"
check fulltext-ignores-word-order "/search?q=report+expense" 200 "d['totalHits']==10"
check content-highlight "/search?q=reimbursement&highlight=true&pageSize=3" 200 \
  "len(d['hits'])==3 and all('<em>reimbursement</em>' in ' '.join(h['highlights']['content']).lower() for h in d['hits'])"
check no-highlight-by-default "/search?q=reimbursement&pageSize=3" 200 \
  "len(d['hits'])==3 and all(h['highlights']=={'title':[],'content':[]} for h in d['hits'])"

# Filters by tag, correspondent and document type, alone and combined.
check filter-tag "/search?q=agreement&tag=legal&pageSize=20" 200 "d['totalHits']==10 and all(cat(i)==2 for i in ids)"
check filter-several-tags-are-or "/search?q=document&tag=finance&tag=legal&pageSize=50" 200 \
  "d['totalHits']==20 and all(cat(i) in (1,2) for i in ids)"
check filter-correspondent "/search?q=policy&correspondent=Stark+Insurance&pageSize=20" 200 \
  "d['totalHits']==10 and all(cat(i)==7 for i in ids)"
check filter-document-type "/search?q=tax&documentType=form&pageSize=20" 200 "d['totalHits']==10 and all(cat(i)==5 for i in ids)"
check filters-combine-with-and "/search?q=document&tag=finance&correspondent=Globex+Ltd" 200 "d['totalHits']==0"
check filters-combined-match "/search?q=document&tag=insurance&correspondent=Stark+Insurance&documentType=policy&pageSize=50" 200 \
  "d['totalHits']==10 and all(cat(i)==7 for i in ids)"
check filter-created-range "/search?q=document&createdAfter=2026-02-01T00:00:00Z&createdBefore=2026-02-10T23:59:59Z&ordering=createdDescending&pageSize=20" 200 \
  "ids==[str(n) for n in range(41,31,-1)]"

# Pagination with deterministic ordering.
check pagination-page-1 "/search?q=document&ordering=createdDescending&page=1&pageSize=10" 200 \
  "d['totalHits']==80 and ids==[str(n) for n in range(80,70,-1)] and [h['rank'] for h in d['hits']]==list(range(1,11))"
check pagination-page-2 "/search?q=document&ordering=createdDescending&page=2&pageSize=10" 200 \
  "ids==[str(n) for n in range(70,60,-1)] and [h['rank'] for h in d['hits']]==list(range(11,21))"
check pagination-past-the-end "/search?q=document&ordering=createdDescending&page=9&pageSize=10" 200 \
  "d['totalHits']==80 and d['hits']==[]"
check ordering-keeps-scores "/search?q=expense&ordering=createdDescending&pageSize=3" 200 \
  "ids==['73','65','57'] and all(h['score']>0 for h in d['hits'])"

# Semantic and hybrid search with real embeddings (Ollama, all-minilm, 384 dimensions).
check lexical-search-misses-paraphrase "/search?q=reimburse+my+doctor+visit&mode=fulltext" 200 "d['totalHits']==0"
check semantic-finds-paraphrase-health "/search?q=reimburse+my+doctor+visit&mode=semantic&pageSize=5" 200 \
  "len(ids)==5 and all(cat(i)==4 for i in ids)"
check semantic-finds-paraphrase-utilities "/search?q=pay+for+electricity+usage&mode=semantic&pageSize=5" 200 \
  "len(ids)==5 and all(cat(i)==0 for i in ids)"
check semantic-finds-paraphrase-legal "/search?q=signed+work+contract+terms&mode=semantic&pageSize=5" 200 \
  "len(ids)==5 and all(cat(i)==2 for i in ids)"
check hybrid-finds-paraphrase-health "/search?q=reimburse+my+doctor+visit&mode=hybrid&pageSize=5" 200 \
  "len(ids)==5 and all(cat(i)==4 for i in ids)"
check hybrid-keeps-lexical-matches "/search?q=expense+report&mode=hybrid&pageSize=10&highlight=true" 200 \
  "len(ids)==10 and sum(1 for i in ids if cat(i)==1)>=8"
check semantic-filter-applies-before-top-k "/search?q=budget+approval&mode=semantic&tag=finance&pageSize=5" 200 \
  "len(ids)==5 and all(cat(i)==1 for i in ids)"
check semantic-deep-page-is-accepted "/search?q=tax&mode=semantic&page=3&pageSize=100" 200 "d['hits']==[]"

# Suggest.
check suggest-title "/suggest?q=exp&field=title&limit=3" 200 \
  "d['items']==['expense report 001','expense report 009','expense report 017']"
check suggest-tag "/suggest?q=fin&field=tag" 200 "d['items']==['finance']"
check suggest-correspondent "/suggest?q=acm&field=correspondent" 200 "d['items']==['Acme Corp']"
check suggest-is-case-insensitive "/suggest?q=TAX&field=tag" 200 "d['items']==['tax']"
check suggest-no-match "/suggest?q=zzz&field=title" 200 "d['items']==[]"

# Contract errors.
check error-unknown-mode "/search?q=x&mode=nope" 400 "d['code']=='invalid_request' and d['message']"
check error-page-beyond-result-window "/search?q=x&page=101&pageSize=100" 400 "d['code']=='invalid_request'"
check error-unknown-suggest-field "/suggest?q=x&field=nope" 400 "d['code']=='invalid_request'"

{
  echo
  echo "Checks: $COUNTER, failures: $FAILURES."
} >> "$REPORT"

echo
echo "Report: $REPORT ($COUNTER checks, $FAILURES failures)"
[ "$FAILURES" -eq 0 ]
