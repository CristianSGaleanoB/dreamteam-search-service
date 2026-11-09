#!/usr/bin/env bash
# Demonstrates, against a real Elasticsearch, the mechanism the indexing pipeline relies on to be
# idempotent and to reject stale events: external versioning with the contract field documentVersion.
# It only touches two scratch indices that it deletes at the end, never the lab index.
#
# Usage: scripts/lab06-elasticsearch-idempotency.sh > docs/lab06-evidence/idempotency-versioning.txt
set -uo pipefail

ES="${ELASTICSEARCH_URL:-http://localhost:9200}"
IDX="lab06-idempotency-demo"
BULK="lab06-idempotency-demo-bulk"
PY=""
for candidate in python3 python; do
  if command -v "$candidate" >/dev/null 2>&1 && "$candidate" -c 'import json' >/dev/null 2>&1; then
    PY="$candidate"
    break
  fi
done
[ -n "$PY" ] || { echo "A working python3 or python interpreter is required." >&2; exit 2; }

send() { curl -s -H 'Content-Type: application/json' "$@"; }
summary() { "$PY" -c "
import sys, json
d = json.load(sys.stdin)
print(d['result'], 'version', d['_version']) if 'result' in d else print(d.get('status'), d.get('error', {}).get('type'))
"; }

curl -s -X DELETE "$ES/$IDX" >/dev/null
curl -s -X DELETE "$ES/$BULK" >/dev/null

echo "# Elasticsearch external versioning with documentVersion (contract search-projection-upsert.v1)"
send -X PUT "$ES/$IDX" -d '{"mappings":{"properties":{"title":{"type":"text"}}}}' >/dev/null

echo
echo "1) UPSERT documentId=42 documentVersion=7 (first delivery)"
send -X PUT "$ES/$IDX/_doc/42?version=7&version_type=external" -d '{"title":"Quarterly expense report v7"}' | summary
echo "2) Same event redelivered (documentVersion=7): rejected, nothing changes"
send -X PUT "$ES/$IDX/_doc/42?version=7&version_type=external" -d '{"title":"Quarterly expense report v7"}' | summary
echo "3) Stale event arrives late (documentVersion=6): rejected"
send -X PUT "$ES/$IDX/_doc/42?version=6&version_type=external" -d '{"title":"OLD title v6"}' | summary
echo "4) Newer event (documentVersion=8): applied"
send -X PUT "$ES/$IDX/_doc/42?version=8&version_type=external" -d '{"title":"Quarterly expense report v8"}' | summary
echo "5) DELETE documentVersion=9: applied"
send -X DELETE "$ES/$IDX/_doc/42?version=9&version_type=external" | summary
echo "6) Stale UPSERT (documentVersion=8) after the delete: rejected, the document is not resurrected"
send -X PUT "$ES/$IDX/_doc/42?version=8&version_type=external" -d '{"title":"zombie v8"}' | summary
curl -s -X POST "$ES/$IDX/_refresh" >/dev/null
echo -n "7) Documents visible in the index after all of the above: "
curl -s "$ES/$IDX/_count" | "$PY" -c "import sys, json; print(json.load(sys.stdin)['count'])"

echo
echo "8) Bulk re-index of the same 80 documentIds twice, in a fresh scratch index"
curl -s -X PUT "$ES/$BULK" >/dev/null
"$PY" - "$ES" "$BULK" <<'PYTHON'
import json
import subprocess
import sys

es, index = sys.argv[1], sys.argv[2]
lines = []
for number in range(1, 81):
    lines.append(json.dumps({"index": {"_id": str(number), "version": 1, "version_type": "external"}}))
    lines.append(json.dumps({"title": f"doc {number}"}))
body = "\n".join(lines) + "\n"

for run in (1, 2):
    raw = subprocess.run(
        ["curl", "-s", "-X", "POST", f"{es}/{index}/_bulk?refresh=true",
         "-H", "Content-Type: application/x-ndjson", "--data-binary", "@-"],
        input=body, capture_output=True, text=True).stdout
    result = json.loads(raw)
    statuses = sorted({item["index"]["status"] for item in result["items"]})
    print(f"   bulk run {run}: errors={result['errors']} item statuses={statuses}")
PYTHON
echo -n "   documents after two bulk runs: "
curl -s "$ES/$BULK/_count" | "$PY" -c "import sys, json; print(json.load(sys.stdin)['count'])"
echo "   (the second run answers 409 for every item: a redelivery is a no-op and nothing is duplicated)"

curl -s -X DELETE "$ES/$IDX" >/dev/null
curl -s -X DELETE "$ES/$BULK" >/dev/null
