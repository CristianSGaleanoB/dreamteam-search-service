
#!/usr/bin/env bash
set -euo pipefail

mode="${1:-elasticsearch}"

case "$mode" in
  elasticsearch|opensearch|both) ;;
  *)
    echo "Usage: $0 {elasticsearch|opensearch|both}" >&2
    exit 2
    ;;
esac

for command in docker curl python3; do
  if ! command -v "$command" >/dev/null 2>&1; then
    echo "Required command unavailable: $command" >&2
    exit 1
  fi
done

docker info >/dev/null 2>&1 || {
  echo "Docker daemon is unavailable." >&2
  exit 1
}

docker compose version >/dev/null 2>&1 || {
  echo "Docker Compose is unavailable." >&2
  exit 1
}

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$root"

compose=(docker compose -f compose.search-engines.yaml)

port_open() {
  python3 - "$1" <<'PY'
import socket
import sys

with socket.socket() as sock:
    sock.settimeout(0.5)
    sys.exit(sock.connect_ex(("127.0.0.1", int(sys.argv[1]))) != 0)
PY
}

engine_ready() {
  local provider=$1
  local url=$2

  curl -fsS --connect-timeout 2 --max-time 5 "$url" |
    python3 -c '
import json
import sys

try:
    data = json.load(sys.stdin)
    version = data["version"]

    if sys.argv[1] == "Elasticsearch":
        valid = (
            version.get("number") == "8.19.0"
            and version.get("distribution") != "opensearch"
            and data.get("tagline") == "You Know, for Search"
        )
    else:
        valid = (
            version.get("number") == "2.19.7"
            and version.get("distribution") == "opensearch"
        )

    sys.exit(0 if valid else 1)
except (ValueError, KeyError, TypeError):
    sys.exit(1)
' "$provider"
}

valkey_ready() {
  python3 - <<'PY'
import socket
import sys

try:
    with socket.create_connection(("127.0.0.1", 16379), timeout=2) as sock:
        sock.settimeout(2)
        sock.sendall(b"*1\r\n$4\r\nPING\r\n")
        with sock.makefile("rb") as response:
            sys.exit(0 if response.readline(128) == b"+PONG\r\n" else 1)
except OSError:
    sys.exit(1)
PY
}

start_dependency() {
  local service=$1
  local profile=$2
  local port=$3

  if port_open "$port"; then
    echo "$service: reusing existing service at 127.0.0.1:$port"
  else
    echo "$service: starting Compose dependency"
    "${compose[@]}" --profile "$profile" up -d --no-recreate "$service"
  fi
}

wait_ready() {
  local name=$1
  local attempts=$2
  shift 2

  for ((attempt=1; attempt<=attempts; attempt++)); do
    if "$@" >/dev/null 2>&1; then
      echo "$name: ready"
      return 0
    fi

    sleep 1
  done

  echo "FAIL: $name unavailable or incompatible." >&2
  return 1
}

start_dependency valkey dependencies 16379

if [[ "$mode" == elasticsearch || "$mode" == both ]]; then
  start_dependency elasticsearch elasticsearch 19200
fi

if [[ "$mode" == opensearch || "$mode" == both ]]; then
  start_dependency opensearch opensearch 19201
fi

wait_ready "Valkey (127.0.0.1:16379)" 30 valkey_ready

if [[ "$mode" == elasticsearch || "$mode" == both ]]; then
  wait_ready "Elasticsearch (127.0.0.1:19200)" 90 \
    engine_ready Elasticsearch http://127.0.0.1:19200/
fi

if [[ "$mode" == opensearch || "$mode" == both ]]; then
  wait_ready "OpenSearch (127.0.0.1:19201)" 90 \
    engine_ready OpenSearch http://127.0.0.1:19201/
fi

echo "Infrastructure ready. Search API consumer is not started."
