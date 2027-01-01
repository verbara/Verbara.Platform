#!/usr/bin/env bash
# test_check_verified_stack_start.sh — stub binaries for scripts/check-verified-stack-start.sh.
#
# The check guards `AOT Publish (Api)`: a check that cannot fail reads there exactly like a stack that starts. Each case
# runs it on a copy of the shipped compose file (only its two ports changed to free ones) and of its example, with a stub
# in place of the Api. Nothing here starts a container: the check calls `docker compose config` only, and a `docker`
# wrapper first on PATH refuses any other call. Needs docker compose, python3, curl and openssl.
# CHECK_VERIFIED_STACK_START runs every case against another copy of the check (negative control).
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CHECK="${CHECK_VERIFIED_STACK_START:-$SCRIPT_DIR/../check-verified-stack-start.sh}"
DOCKER_DIR="$SCRIPT_DIR/../../docker"
fails=0; pass=0
ok()  { pass=$((pass + 1)); }
bad() { echo "FAIL: $1"; fails=$((fails + 1)); }

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

mkdir "$WORK/bin"
cat >"$WORK/bin/docker" <<SH
#!/bin/bash
case " \$* " in
  " compose "*" config --format json ") exec "$(command -v docker)" "\$@" ;;
  *) echo "docker \$*" >>"$WORK/docker-refused"; echo "stub docker: refused: \$*" >&2; exit 99 ;;
esac
SH
chmod +x "$WORK/bin/docker"

# The stub Api. It reads its mode from a file, because the check hands it no variable of ours, and its own environment
# from /proc, which shows it as given.
PYTHON="$(python3 -c 'import sys; print(sys.executable)')"
cat >"$WORK/stub-api" <<PY
#!$PYTHON
import http.server, os, re, signal, sys, threading, time

work = "$WORK"
mode = open(os.path.join(work, "mode")).read().strip()
with open("/proc/self/environ", "rb") as fh:
    given = dict(e.split("=", 1) for e in fh.read().decode().split("\0") if e)
with open(os.path.join(work, "given"), "w") as fh:
    fh.writelines(f"{k}={v}\n" for k, v in sorted(given.items()))
with open(os.path.join(work, "pid"), "w") as fh:
    fh.write(str(os.getpid()))

if mode == "refuses":
    print("Production configuration errors:\n  - CORS_ORIGINS must not contain '*' in production", flush=True)
    sys.exit(1)

class Health(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200 if self.path == "/health/ready" and mode != "not-ready" else 503)
        self.end_headers()
    def log_message(self, *args):
        pass

port = int(re.search(r":(\d+)", given["ASPNETCORE_URLS"]).group(1))
server = http.server.ThreadingHTTPServer(("127.0.0.1", port), Health)
threading.Thread(target=server.serve_forever, daemon=True).start()
signal.signal(signal.SIGTERM, lambda *_: os._exit(0))
while True:
    time.sleep(0.05)
PY
chmod +x "$WORK/stub-api"

free_ports() {
  python3 -c 'import socket
s = [socket.socket() for _ in range(2)]
[x.bind(("127.0.0.1", 0)) for x in s]
print(*[x.getsockname()[1] for x in s])'
}

# fresh <mode>: new copies of the two shipped files, on free ports.
fresh() {
  local public internal
  read -r public internal < <(free_ports)
  PORT=$public
  sed "s|http://+:5000;http://+:5001|http://+:$public;http://+:$internal|" "$DOCKER_DIR/docker-compose.verified.yml" >"$WORK/stack.yml"
  grep -q "http://+:$public;" "$WORK/stack.yml" || { echo "the compose file no longer sets ASPNETCORE_URLS as expected"; exit 1; }
  cp "$DOCKER_DIR/.env.verified.example" "$WORK/stack.env.example"
  rm -f "$WORK/given" "$WORK/pid"
  echo "$1" >"$WORK/mode"
}

# check [bound]: runs the check; sets out and rc.
check() {
  out=$(PATH="$WORK/bin:$PATH" VERIFIED_STACK_COMPOSE="$WORK/stack.yml" VERIFIED_STACK_EXAMPLE="$WORK/stack.env.example" \
    VERIFIED_STACK_POSTGRES="Host=db;Database=d;Username=u;Password=p" VERIFIED_STACK_REDIS="redis:6379" \
    CORS_ORIGINS=https://from-the-caller.example.test STRAY_SETTING=1 bash "$CHECK" "$WORK/stub-api" "${1:-20}" 2>&1)
  rc=$?
}

# expect <case> <rc> <text>...: the verdict, and that no stub is left.
expect() {
  local name=$1 want=$2 text
  shift 2
  [ "$rc" -eq "$want" ] || { bad "$name: exit $rc, wanted $want: $out"; return; }
  for text in "$@"; do grep -qF -- "$text" <<<"$out" || { bad "$name: output lacks '$text': $out"; return; }; done
  if [ -f "$WORK/pid" ] && kill -0 "$(cat "$WORK/pid")" 2>/dev/null; then
    kill -KILL "$(cat "$WORK/pid")"
    bad "$name: the process outlived the check"
    return
  fi
  ok
}
not_started() { if [ -f "$WORK/pid" ]; then bad "$1: the binary was started"; else ok; fi; }

fresh ready; check; expect ready 0 'PASS: ready'

# The binary gets the settings the compose file names, and no other: not the caller's variables, not PATH.
want=$(python3 - "$WORK/stack.yml" <<'PY'
import re, sys
text = open(sys.argv[1]).read().split("  platform-web:")[0].split("    environment:\n")[1].split("    ports:")[0]
print("\n".join(sorted(re.findall(r"^      ([A-Za-z_]+): ", text, re.MULTILINE))))
PY
)
got=$(cut -d= -f1 "$WORK/given" | sort)
if [ -n "$want" ] && [ "$(LC_ALL=C sort <<<"$want")" = "$(LC_ALL=C sort <<<"$got")" ]; then ok
else bad "environment: the file names [$want], the binary got [$got]"; fi
if grep -qx 'CORS_ORIGINS=https://console.example.test' "$WORK/given"; then ok; else bad "the caller's CORS_ORIGINS reached the binary"; fi
if grep -qx 'Asterisk__Ami__Hostname=' "$WORK/given"; then ok; else bad "the empty Asterisk host did not reach the binary"; fi
if grep -qxF 'ConnectionStrings__Postgres=Host=db;Database=d;Username=u;Password=p' "$WORK/given"; then ok
else bad "the connection string changed on the way"; fi

fresh refuses;   check;   expect refuses 1 'exited with 1' "CORS_ORIGINS must not contain '*'"
fresh not-ready; check 2; expect not-ready 1 'not ready within 2 s'

# A variable compose requires and the example lacks: new in the file, or dropped from the example.
fresh ready
sed -i 's|^    environment:$|&\n      New__Setting: ${NEW_SETTING:?NEW_SETTING is required}|' "$WORK/stack.yml"
check; expect new-variable 1 'NEW_SETTING'; not_started new-variable
# ASTERISK_AMI_HOSTNAME is the only guard of the `?` in the compose file: check-env-example-startup-settings.py also accepts
# `${ASTERISK_AMI_HOSTNAME:-}`, which would turn telephony off without a word for an operator who lacks the line.
for name in CORS_ORIGINS ASTERISK_AMI_HOSTNAME; do
  fresh ready
  sed -i "/^$name=/d" "$WORK/stack.env.example"
  check; expect "example without $name" 1 "$name is required"; not_started "example without $name"
done

# Something already answers on the port: it must not read as the Api.
fresh ready
ASPNETCORE_URLS="http://+:$PORT" "$WORK/stub-api" >/dev/null 2>&1 &
squatter=$!
for _ in $(seq 1 50); do curl -fsS -o /dev/null --max-time 1 "http://127.0.0.1:$PORT/health/ready" 2>/dev/null && break; sleep 0.1; done
check
kill -KILL "$squatter" 2>/dev/null; wait "$squatter" 2>/dev/null
expect squatter 1 'already answers'

# Usage errors are not verdicts.
bash "$CHECK" >/dev/null 2>&1; [ "$?" -eq 2 ] && ok || bad "no argument must exit 2"
VERIFIED_STACK_POSTGRES=x VERIFIED_STACK_REDIS=x bash "$CHECK" /nonexistent >/dev/null 2>&1; [ "$?" -eq 2 ] && ok || bad "a missing binary must exit 2"
env -u VERIFIED_STACK_POSTGRES bash "$CHECK" "$WORK/stub-api" >/dev/null 2>&1; [ "$?" -eq 2 ] && ok || bad "no database must exit 2"

if [ -e "$WORK/docker-refused" ]; then bad "the check called docker for more than config: $(cat "$WORK/docker-refused")"; else ok; fi

echo "$pass passed, $fails failed"
[ "$fails" -eq 0 ]
