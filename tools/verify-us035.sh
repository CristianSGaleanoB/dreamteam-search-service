#!/usr/bin/env bash
set -euo pipefail
logs=$(mktemp -d "${TMPDIR:-/tmp}/us035-verify.XXXXXX")
step=setup
trap 'rc=$?; if ((rc)); then echo "FAIL ($rc): $step. Logs: $logs" >&2; else echo "PASS. Logs: $logs"; fi' EXIT
run() { step=$1; shift; "$@" >"$logs/$step.log" 2>&1; }
tests() {
  local name=$1
  shift
  run "$name" dotnet test SearchService.slnx -c Release --no-build -m:1 -v:q \
    --logger "trx;LogFileName=$name.trx" --results-directory "$logs" "$@"
}
report() {
  python3 - "$logs" <<'PY'
import os, pathlib, sys, xml.etree.ElementTree as ET
for path in sorted(pathlib.Path(sys.argv[1]).glob("*.trx")):
    root = ET.parse(path)
    counts = root.find(".//{*}Counters").attrib
    print(path.stem, *(f"{k}={counts.get(k, 0)}" for k in ("passed", "failed", "notExecuted")))
    if path.stem == "focused" and os.getenv("US035_TEST_DISPOSABLE") == "true":
        live = [r for r in root.iterfind(".//{*}UnitTestResult")
                if "CandidateSearchLiveIntegrationTests" in r.get("testName", "")]
        if len(live) != 2 or any(r.get("outcome") != "Passed" for r in live):
            sys.exit("Both disposable provider tests must pass when live verification is enabled.")
PY
}
run build dotnet build SearchService.slnx -c Release -m:1 -v:q
tests focused --filter 'FullyQualifiedName~Candidate|FullyQualifiedName~SearchQueryAdapterTests' || { rc=$?; report || exit "$rc"; exit "$rc"; }
tests full || { rc=$?; report || exit "$rc"; exit "$rc"; }
step=counts
report
run format dotnet format SearchService.slnx --verify-no-changes --no-restore -v:q
run whitespace git diff --check
