
#!/usr/bin/env bash
set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$root"

for command in dotnet python3 git; do
  if ! command -v "$command" >/dev/null 2>&1; then
    echo "Required command unavailable: $command" >&2
    exit 1
  fi
done

if [[ -n "${US037_VERIFY_LOG_DIR:-}" ]]; then
  mkdir -p "$US037_VERIFY_LOG_DIR"
  log_dir=$(mktemp -d "$US037_VERIFY_LOG_DIR/run.XXXXXX")
else
  log_dir=$(mktemp -d "${TMPDIR:-/tmp}/us037-verify.XXXXXX")
fi

overall=0

# Prevent inherited test configuration from affecting verification.
unset SEARCH_TEST_SECURE_PROVIDER
unset SEARCH_TEST_SECURE_ENDPOINT
unset SEARCH_TEST_SECURE_USERNAME
unset SEARCH_TEST_SECURE_PASSWORD

unset SEARCH_TEST_ELASTICSEARCH
unset SEARCH_TEST_OPENSEARCH

unset US033_TEST_PROVIDER
unset US033_TEST_ELASTICSEARCH
unset US033_TEST_OPENSEARCH

unset US034_TEST_ELASTICSEARCH
unset US034_TEST_OPENSEARCH

unset US035_TEST_DISPOSABLE
unset US035_TEST_ELASTICSEARCH
unset US035_TEST_OPENSEARCH

unset US037_TEST_DISPOSABLE
unset US037_TEST_VALKEY_PORT
unset US037_TEST_ELASTICSEARCH
unset US037_TEST_OPENSEARCH

echo "Detailed logs: $log_dir"

# Verify actual providers and broker protocol readiness.
python3 - <<'PY'
import json
import socket
import sys
import urllib.request

def check_engine(name, url, expected_version):
    with urllib.request.urlopen(url, timeout=5) as response:
        data = json.load(response)

    version = data["version"]

    if version["number"] != expected_version:
        raise RuntimeError(f"{name}: unexpected version")

    if name == "OpenSearch":
        if version.get("distribution") != "opensearch":
            raise RuntimeError("OpenSearch: unexpected provider")
    else:
        if (
            version.get("distribution") == "opensearch"
            or data.get("tagline") != "You Know, for Search"
        ):
            raise RuntimeError("Elasticsearch: unexpected provider")

    print(f"PASS dependency: {name} {expected_version}")

try:
    check_engine("Elasticsearch", "http://127.0.0.1:19200/", "8.19.0")
    check_engine("OpenSearch", "http://127.0.0.1:19201/", "2.19.7")

    with socket.create_connection(("127.0.0.1", 16379), timeout=3) as sock:
        sock.settimeout(3)
        sock.sendall(b"*1\r\n$4\r\nPING\r\n")

        with sock.makefile("rb") as response:
            if response.readline(128) != b"+PONG\r\n":
                raise RuntimeError("Valkey: invalid PING response")

    print("PASS dependency: Valkey")

except Exception as error:
    print(f"FAIL required dependency: {error}", file=sys.stderr)
    sys.exit(1)
PY

run_simple() {
  local name=$1
  shift

  echo "Running $name..."

  if "$@" >"$log_dir/$name.log" 2>&1; then
    echo "PASS $name"
  else
    local code=$?
    echo "FAIL $name (exit $code)"
    return "$code"
  fi
}

validate_trx() {
  local name=$1
  local policy=$2

  python3 - "$log_dir/$name.trx" "$name" "$policy" <<'PY'
import collections
import sys
import xml.etree.ElementTree as ET

path, name, policy = sys.argv[1:]
namespace = {
    "t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
}

try:
    root = ET.parse(path).getroot()

    counters = root.find(".//t:Counters", namespace)
    if counters is None:
        raise ValueError("TRX counters missing")

    results = root.findall(".//t:UnitTestResult", namespace)
    outcomes = collections.Counter(
        result.get("outcome", "Unknown")
        for result in results
    )

    total = int(counters["total"] if False else counters.get("total", "0"))
    passed = outcomes["Passed"]
    failed = outcomes["Failed"]

    skipped_outcomes = {"NotExecuted", "Skipped"}
    skipped = sum(outcomes[value] for value in skipped_outcomes)

    other = len(results) - passed - failed - skipped

    if total <= 0 or total != len(results):
        raise ValueError(
            f"Inconsistent result count: total={total}, results={len(results)}"
        )

    if passed != int(counters.get("passed", "0")):
        raise ValueError("Passed counter does not match individual results")

    if failed != int(counters.get("failed", "0")):
        raise ValueError("Failed counter does not match individual results")

    print(
        f"{name}: total={total} passed={passed} "
        f"failed={failed} skipped={skipped} other={other}"
    )

    unexpected_skips = []

    for result in results:
        outcome = result.get("outcome", "Unknown")
        test_name = result.get("testName", "Unknown test")

        if outcome == "Passed":
            continue

        print(f"  {outcome}: {test_name}")

        if outcome in skipped_outcomes:
            allowed = (
                policy == "allow-optional"
                or (
                    policy == "allow-tls"
                    and "Trusted_tls_engine_accepts_valid_credentials"
                    in test_name
                )
            )

            if not allowed:
                unexpected_skips.append(test_name)

    if passed == 0 or failed or other or unexpected_skips:
        if unexpected_skips:
            print("FAIL: required tests were skipped", file=sys.stderr)
        sys.exit(1)

except Exception as error:
    print(f"FAIL {name}: invalid TRX: {error}", file=sys.stderr)
    sys.exit(1)
PY
}

run_group() {
  local name=$1
  local policy=$2
  shift 2

  echo "Running $name..."

  local test_exit=0
  local report_exit=0

  "$@" \
    --logger "trx;LogFileName=$name.trx" \
    --results-directory "$log_dir" \
    >"$log_dir/$name.log" 2>&1 || test_exit=$?

  validate_trx "$name" "$policy" \
    >"$log_dir/$name.summary" 2>&1 || report_exit=$?

  if [[ "$test_exit" -eq 0 && "$report_exit" -eq 0 ]]; then
    echo "PASS $name"
  else
    echo "FAIL $name"
    overall=1
  fi
}

run_simple restore dotnet restore SearchService.slnx

run_simple build dotnet build SearchService.slnx \
  -c Release --no-restore -m:1 -v:q

test_command=(
  dotnet test SearchService.slnx
  -c Release
  --no-build
  -m:1
  -v:q
)

run_group focused-consumer required \
  "${test_command[@]}" \
  --filter 'FullyQualifiedName~IndexingConsumerTests|FullyQualifiedName~ReconstructionFeedTests|FullyQualifiedName~ReconstructionActivationTests'

run_group live-us037 required \
  env \
    US037_TEST_DISPOSABLE=true \
    US037_TEST_VALKEY_PORT=16379 \
    US037_TEST_ELASTICSEARCH=http://127.0.0.1:19200/ \
    US037_TEST_OPENSEARCH=http://127.0.0.1:19201/ \
  "${test_command[@]}" \
  --filter 'FullyQualifiedName~ReconstructionLiveTests|FullyQualifiedName~IndexingConsumerLiveTests'

run_group us032 allow-tls \
  env \
    SEARCH_TEST_ELASTICSEARCH=http://127.0.0.1:19200/ \
    SEARCH_TEST_OPENSEARCH=http://127.0.0.1:19201/ \
  "${test_command[@]}" \
  --filter 'FullyQualifiedName~SearchEngineLiveIntegrationTests'

# Provider-specific compatibility scenarios use separate endpoints.
run_group us033-compatibility required \
  env \
    US033_TEST_ELASTICSEARCH=http://127.0.0.1:19200/ \
    US033_TEST_OPENSEARCH=http://127.0.0.1:19201/ \
  "${test_command[@]}" \
  --filter 'FullyQualifiedName~SearchIndexProviderCompatibilityTests'

# Shared index-management scenarios use US033_TEST_ELASTICSEARCH
# for the selected provider's endpoint.
run_group us033-elasticsearch required \
  env \
    US033_TEST_ELASTICSEARCH=http://127.0.0.1:19200/ \
    US033_TEST_PROVIDER=Elasticsearch \
  "${test_command[@]}" \
  --filter 'FullyQualifiedName~SearchIndexLiveTests'

run_group us033-opensearch required \
  env \
    US033_TEST_ELASTICSEARCH=http://127.0.0.1:19201/ \
    US033_TEST_PROVIDER=OpenSearch \
  "${test_command[@]}" \
  --filter 'FullyQualifiedName~SearchIndexLiveTests'

run_group us034 required \
  env \
    US034_TEST_ELASTICSEARCH=http://127.0.0.1:19200/ \
    US034_TEST_OPENSEARCH=http://127.0.0.1:19201/ \
  "${test_command[@]}" \
  --filter 'FullyQualifiedName~IndexingOperationLiveTests|FullyQualifiedName~IndexingVisibilityTests'

run_group us035 required \
  env \
    US035_TEST_DISPOSABLE=true \
    US035_TEST_ELASTICSEARCH=http://127.0.0.1:19200/ \
    US035_TEST_OPENSEARCH=http://127.0.0.1:19201/ \
  "${test_command[@]}" \
  --filter 'FullyQualifiedName~CandidateSearchLiveIntegrationTests'

# Default regression suite without optional live-test variables.
# Required live scenarios have already been verified separately.
run_group full allow-optional "${test_command[@]}"

run_simple format dotnet format SearchService.slnx \
  --verify-no-changes --no-restore -v:q || overall=1

if git diff --check && git diff --cached --check; then
  echo "PASS git-diff-check"
else
  echo "FAIL git-diff-check"
  overall=1
fi

echo
echo "Verification summary:"

for name in \
  focused-consumer \
  live-us037 \
  us032 \
  us033-compatibility \
  us033-elasticsearch \
  us033-opensearch \
  us034 \
  us035 \
  full
do
  cat "$log_dir/$name.summary"
done

echo
echo "Detailed logs and TRX directory: $log_dir"
echo "Overall exit code: $overall"

exit "$overall"
