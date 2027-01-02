#!/usr/bin/env bash
# check-verified-stack-start.sh — starts a published Api binary with the settings the verified stack gives it, and fails
# unless it becomes ready.
#
#   check-verified-stack-start.sh <binary> [ready-bound-seconds]
#
# It copies docker/.env.verified.example, fills in only what an operator must supply, renders
# docker/docker-compose.verified.yml with it (`docker compose config`, no daemon needed), and starts <binary> from its own
# directory with the environment of platform-api and NOTHING else (`env -i`). So a setting the Api needs and the two
# files do not name stops the start here, as it would for an operator. Do not add a setting to this script to make it
# pass: add it to the two files.
#
# It fills SERVICE_KEY (generated), PG_CONNECTION_STRING and REDIS_CONNECTION_STRING (from VERIFIED_STACK_POSTGRES and
# VERIFIED_STACK_REDIS), PUBLIC_BASE_URL and CORS_ORIGINS, each only when the example has a line for it. The Api listens
# on the ports of the compose file's ASPNETCORE_URLS, so they must be free.
#
# Not tested here: the images, the mounts and the console.
#
# Environment:
#   VERIFIED_STACK_POSTGRES  Npgsql connection string of a database the Api may migrate (required)
#   VERIFIED_STACK_REDIS     Redis connection string (required)
#   VERIFIED_STACK_COMPOSE   the compose file, VERIFIED_STACK_EXAMPLE its example (default: this repository's)
#   VERIFIED_STACK_LOG       where the binary's output goes (default: a temporary file, removed at the end)
#
# Exit: 0 ready, 1 the stack or the Api does not start, 2 usage. Stub binaries: scripts/tests/test_check_verified_stack_start.sh.
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
COMPOSE=${VERIFIED_STACK_COMPOSE:-$ROOT/docker/docker-compose.verified.yml}
EXAMPLE=${VERIFIED_STACK_EXAMPLE:-$ROOT/docker/.env.verified.example}

say() { echo "check-verified-stack-start: $*"; }
usage() { say "$*" >&2; exit 2; }

[ "$#" -ge 1 ] && [ "$#" -le 2 ] || usage "usage: $0 <binary> [ready-bound-seconds]"
[ -x "$1" ] && [ -f "$1" ] || usage "not an executable file: $1"
BIN="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
BOUND=${2:-120}
[ -n "${VERIFIED_STACK_POSTGRES:-}" ] && [ -n "${VERIFIED_STACK_REDIS:-}" ] \
  || usage "set VERIFIED_STACK_POSTGRES and VERIFIED_STACK_REDIS"
for f in "$COMPOSE" "$EXAMPLE"; do [ -f "$f" ] || usage "no such file: $f"; done
for tool in docker python3 curl openssl; do command -v "$tool" >/dev/null 2>&1 || usage "$tool not found"; done

WORK="$(mktemp -d)"
LOG=${VERIFIED_STACK_LOG:-$WORK/api.log}
: >"$LOG"
pid=""
stop_api() {
  [ -n "$pid" ] || return 0
  kill -TERM "$pid" 2>/dev/null
  for _ in $(seq 1 150); do kill -0 "$pid" 2>/dev/null || break; sleep 0.2; done
  kill -KILL "$pid" 2>/dev/null
  wait "$pid" 2>/dev/null
  pid=""
}
trap 'stop_api; rm -rf "$WORK"' EXIT
trap 'exit 130' INT TERM

fail() {
  say "FAIL: $*"
  if [ -s "$LOG" ]; then say "the Api's output, last 60 lines:"; tail -n 60 "$LOG"; fi
  exit 1
}

# The operator's step: copy the example, fill in the lines it has.
SERVICE_KEY="$(openssl rand -hex 32)" PG_CONNECTION_STRING=$VERIFIED_STACK_POSTGRES \
REDIS_CONNECTION_STRING=$VERIFIED_STACK_REDIS PUBLIC_BASE_URL=https://console.example.test \
CORS_ORIGINS=https://console.example.test python3 - "$EXAMPLE" "$WORK/.env" <<'PY' || fail "cannot fill in $EXAMPLE"
import os, re, sys
FILLED = ("SERVICE_KEY", "PG_CONNECTION_STRING", "REDIS_CONNECTION_STRING", "PUBLIC_BASE_URL", "CORS_ORIGINS")
with open(sys.argv[1], encoding="utf-8") as src, open(sys.argv[2], "w", encoding="utf-8") as out:
    for line in src:
        m = re.match(r"([A-Z_]+)=", line)
        out.write(f"{m.group(1)}='{os.environ[m.group(1)]}'\n" if m and m.group(1) in FILLED else line)
PY

# The caller's own variables would win over --env-file, so compose gets none of them.
if ! env -i PATH="$PATH" HOME="${HOME:-/}" ${DOCKER_CONFIG:+DOCKER_CONFIG="$DOCKER_CONFIG"} \
  docker compose --env-file "$WORK/.env" -f "$COMPOSE" config --format json >"$WORK/stack.json" 2>"$WORK/compose.err"; then
  cat "$WORK/compose.err"
  fail "compose refuses the stack with $(basename "$EXAMPLE") filled in; a variable it names needs a line there"
fi
cat "$WORK/compose.err" >&2

python3 - "$WORK/stack.json" >"$WORK/api.env" <<'PY' || fail "no platform-api environment in $COMPOSE"
import json, sys
with open(sys.argv[1], encoding="utf-8") as fh:
    environment = json.load(fh)["services"]["platform-api"]["environment"]
for key, value in environment.items():
    if value is not None:  # `KEY` with no value and nothing to pass through: the container does not get it either
        sys.stdout.write(f"{key}={str(value).replace('$$', '$')}\0")  # `config` escapes each $
PY
mapfile -d '' -t API_ENV <"$WORK/api.env"

port=""
for entry in "${API_ENV[@]}"; do
  [[ "$entry" =~ ^ASPNETCORE_URLS=https?://[^:/]+:([0-9]+) ]] && port=${BASH_REMATCH[1]}
done
[ -n "$port" ] || fail "platform-api sets no ASPNETCORE_URLS with a port"
URL="http://127.0.0.1:$port/health/ready"

# Any answer, a 503 included, means somebody else holds the port.
if curl -s -o /dev/null --max-time 2 "$URL"; then fail "$URL already answers before the Api started"; fi

say "starting $(basename "$BIN") with the ${#API_ENV[@]} settings of platform-api in $(basename "$COMPOSE")"
cd "$(dirname "$BIN")" || fail "cannot enter $(dirname "$BIN")"  # appsettings.json is read from the working directory
env -i "${API_ENV[@]}" "$BIN" >"$LOG" 2>&1 &
pid=$!

started=$SECONDS
while [ $((SECONDS - started)) -lt "$BOUND" ]; do
  if ! kill -0 "$pid" 2>/dev/null; then
    wait "$pid"
    rc=$?
    pid=""
    fail "the Api exited with $rc before it was ready"
  fi
  if curl -fsS -o /dev/null --max-time 2 "$URL" 2>/dev/null; then
    say "PASS: ready after $((SECONDS - started)) s"
    exit 0
  fi
  sleep 0.5
done
fail "the Api was not ready within ${BOUND} s"
