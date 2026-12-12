#!/usr/bin/env bash
# verbara-smoke-released.sh — post-release FUNCTIONAL smoke check.
#
# docker/verbara-verify-image.sh proves PROVENANCE only ("this image was
# signed by us"). It never boots the image or exercises it. This script is
# the next gate: bring up the demo-compose substrate pinned to a release's
# cosign-verified digests, wait on binary readiness, and run ONE real
# end-to-end journey against Postgres. Walking-skeleton scope
# (openspec/changes/released-image-smoke) — ONE journey, not full coverage:
#
#   POST /api/v1/setup        creates the host + first Customer tenant AND
#                              their admin users, persisted to Postgres.
#   POST /api/v1/auth/login   re-reads the just-created user from Postgres
#                              and mints a JWT.
#   docker compose stop       stops the api container and reads its exit
#                              code: only 0 passes.
#
# Before the stack starts, one refused-start cell: the same image run on its
# own with an invalid WhatsApp:BaseUrl must refuse to start with exit code 1
# and a log naming the key (hosts-refused-start-exit-cleanly; 139 or 134
# would be the abort() of an unhandled exception).
#
# This is the cheapest journey in docker/demo/demo-reset.sh that proves the
# released api image actually boots, talks to Postgres, and serves a
# request end-to-end — not just that its signature verifies.
#
# Substrate: docker/demo/docker-compose.demo.yml (postgres + redis +
# platform-api only — Asterisk/pstn-emulator/realtime/web/nginx-gateway/
# prometheus/grafana are never started; AsteriskAmiHealthCheck reports
# Healthy when Asterisk:Ami:Hostname is unset — "digital-only deployment",
# see src/Verbara.Platform.Api/Health/AsteriskAmiHealthCheck.cs), re-pinned
# to the released api digest via docker/smoke/docker-compose.smoke-
# override.yml.
#
# Usage:
#   ./verbara-smoke-released.sh [--tag vX.Y.Z] [--local]
#
#   --tag vX.Y.Z   Resolve digests for this release tag instead of the
#                  latest GitHub release.
#   --local        Skip the ghcr.io pull entirely and build+use the demo
#                  compose's own local images (`docker compose build`).
#                  For dev use when ghcr.io pull is infeasible (no
#                  registry auth, size/bandwidth) — does NOT verify the
#                  actually-released artifact; see README note.
#
# Requirements: docker (with compose plugin), curl, python3 (stdlib json
# only — no extra deps, mirrors demo-reset.sh's existing use of python3).
# `gh` is used only to resolve the latest release when neither --tag nor
# --local is given (falls back to the release ledger, the public GitHub copy
# of verbara-website's data/authorized-digests.json, if `gh` is
# unavailable/unauthenticated).
#
# Exit codes:
#   0  smoke journey passed
#   1  journey failed (released images boot but the functional check failed,
#      the api did not exit 0 on a graceful stop, or it did not refuse an
#      invalid setting with exit 1)
#   2  environment/setup error (missing tool, digest resolution failed, etc.)
#   3  readiness timed out (diagnostic-only outer bound — see WAIT_* below)
#
# Always tears the stack down on exit (trap), whether it passed or failed.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEMO_DIR="$SCRIPT_DIR/demo"
COMPOSE_BASE="$DEMO_DIR/docker-compose.demo.yml"
COMPOSE_OVERRIDE="$SCRIPT_DIR/smoke/docker-compose.smoke-override.yml"
ENV_FILE="$DEMO_DIR/.env.demo"
PROJECT_NAME="verbara-smoke"
REFUSED_START_CONTAINER="${PROJECT_NAME}-refused-start"

TAG=""
LOCAL_MODE=false

while [ $# -gt 0 ]; do
  case "$1" in
    --tag)
      TAG="${2:-}"
      if [ -z "$TAG" ]; then
        echo "Error: --tag requires a value (e.g. --tag v2.16.0)" >&2
        exit 2
      fi
      shift 2
      ;;
    --local)
      LOCAL_MODE=true
      shift
      ;;
    -h|--help)
      sed -n '2,61p' "$0" | sed 's/^# \{0,1\}//'
      exit 0
      ;;
    *)
      echo "Error: unknown argument '$1'" >&2
      exit 2
      ;;
  esac
done

log()  { printf '[%s] %s\n' "$(date -u +%H:%M:%S)" "$1"; }
fail() { printf '\n=== SMOKE FAILED: %s ===\n' "$1" >&2; }

STOP_TIMEOUT_SECONDS=60

# The demo stack requires SERVICE_KEY (${SERVICE_KEY:?} in the compose file), and Compose reads it on every call,
# the EXIT trap's `down -v` included; the Api refuses a short or shipped key. Generate one for this run when it is
# unset or left empty, before the first Compose call.
if [ -z "${SERVICE_KEY:-}" ]; then
  SERVICE_KEY="$(openssl rand -hex 32)"
fi
export SERVICE_KEY

COMPOSE=(docker compose -p "$PROJECT_NAME" -f "$COMPOSE_BASE" -f "$COMPOSE_OVERRIDE" --env-file "$ENV_FILE")

teardown() {
  local exit_code=$?
  log "Tearing down smoke stack (exit code so far: $exit_code)..."
  docker rm -f "$REFUSED_START_CONTAINER" >/dev/null 2>&1 || true
  "${COMPOSE[@]}" down -v --remove-orphans >/dev/null 2>&1 || true
  exit "$exit_code"
}
trap teardown EXIT

# ─── 1. Resolve the platform-api image reference ────────────────────────────

if [ "$LOCAL_MODE" = true ]; then
  log "Local mode (--local): building demo compose's own platform-api image."
  # DEVIATION (documented in the implementation manifest): this branch does
  # NOT pull or verify a released ghcr.io digest. It exists so contributors
  # can exercise this script's journey/readiness logic without registry
  # access. It does not substitute for running the default (non-`--local`)
  # path against a real release before trusting a tag.
  ( cd "$DEMO_DIR" && docker compose -p "$PROJECT_NAME" -f "$COMPOSE_BASE" --env-file "$ENV_FILE" build platform-api )
  PLATFORM_API_IMAGE="${PROJECT_NAME}-platform-api"
  # Retag the just-built image under a stable local ref so the override file's
  # `image:` (no build:) resolves without a registry pull.
  docker tag "$(docker compose -p "$PROJECT_NAME" -f "$COMPOSE_BASE" --env-file "$ENV_FILE" images -q platform-api)" \
    "$PLATFORM_API_IMAGE" 2>/dev/null || true
else
  for cmd in curl python3; do
    if ! command -v "$cmd" >/dev/null 2>&1; then
      echo "Error: $cmd not found on PATH." >&2
      exit 2
    fi
  done

  if [ -z "$TAG" ]; then
    log "No --tag given; resolving the latest Verbara.Platform release..."
    if command -v gh >/dev/null 2>&1 && gh auth status >/dev/null 2>&1; then
      TAG="$(gh api repos/verbara/Verbara.Platform/releases/latest --jq '.tag_name' 2>/dev/null || true)"
    fi
    if [ -z "$TAG" ]; then
      LEDGER_URL="https://raw.githubusercontent.com/verbara/verbara-website/main/data/authorized-digests.json"
      log "gh unavailable/unauthenticated; falling back to the release ledger ${LEDGER_URL}."
      if LATEST_JSON="$(curl -fsS "$LEDGER_URL")"; then
        # The ledger holds one entry per image per version and no tag field: the newest
        # Platform version among the api entries, compared as numbers.
        TAG="$(printf '%s' "$LATEST_JSON" | python3 -c "
import sys, json, re
versions = []
for e in json.load(sys.stdin).get('current', []):
    m = re.fullmatch(r'v(\d+)\.(\d+)\.(\d+)', e.get('platform_version', ''))
    if m and e.get('image_ref', '').startswith('ghcr.io/verbara/platform/api:'):
        versions.append((tuple(int(g) for g in m.groups()), m.group(0)))
print(max(versions)[1] if versions else '')
" || true)"
      else
        log "could not fetch the release ledger from ${LEDGER_URL}."
      fi
    fi
    if [ -z "$TAG" ]; then
      fail "could not resolve latest release tag (no gh auth, no reachable authorized-digests.json). Pass --tag explicitly or use --local."
      exit 2
    fi
  fi
  log "Resolving released digest for tag ${TAG}..."

  DIGEST=""
  if command -v gh >/dev/null 2>&1 && gh auth status >/dev/null 2>&1; then
    RELEASE_JSON="$(gh api "repos/verbara/Verbara.Platform/releases/tags/${TAG}" 2>/dev/null || true)"
    if [ -n "$RELEASE_JSON" ]; then
      DIGEST="$(printf '%s' "$RELEASE_JSON" | python3 -c "
import sys, json, re
body = json.load(sys.stdin).get('body', '')
m = re.search(r'\*\*api\*\* \(Native AOT\)\s*\|\s*\`(sha256:[0-9a-f]{64})\`', body)
print(m.group(1) if m else '')
" 2>/dev/null || true)"
    fi
  fi
  if [ -z "$DIGEST" ]; then
    log "Falling back to docker buildx imagetools inspect for the tag's digest..."
    DIGEST="$(docker buildx imagetools inspect "ghcr.io/verbara/platform/api:${TAG}" --format '{{.Manifest.Digest}}' 2>/dev/null || true)"
  fi
  if [ -z "$DIGEST" ]; then
    fail "could not resolve manifest-list digest for ghcr.io/verbara/platform/api:${TAG}"
    exit 2
  fi

  PLATFORM_API_IMAGE="ghcr.io/verbara/platform/api@${DIGEST}"
  log "Resolved: ${PLATFORM_API_IMAGE}"

  # Layer B pre-flight: same signature-only check as verbara-verify-image.sh
  # (same repo-committed key, same --insecure-ignore-tlog posture — see
  # release.yml's own "Verify cosign signature" step for the precedent) so a
  # smoke run never proceeds against an unsigned/tampered image. NOT invoked
  # via verbara-verify-image.sh itself: that script (a) only accepts a
  # `repo:tag` ref and re-derives the digest itself (ours is already
  # digest-form — passing it through mangles the ref into `repo@tag@digest`),
  # and (b) fetches its key over the network (https://verbara.io/keys/cosign.pub).
  # We verify directly against the repo-committed docker/cosign.pub instead,
  # which is byte-identical to .github/cosign.pub (CI digest-reconciliation
  # enforces that parity) and is the same key material that URL serves.
  if command -v cosign >/dev/null 2>&1; then
    log "Verifying cosign signature (Layer B) before pulling..."
    if ! cosign verify --key "$SCRIPT_DIR/cosign.pub" --insecure-ignore-tlog "$PLATFORM_API_IMAGE" >/dev/null 2>&1; then
      fail "cosign signature verification failed for ${PLATFORM_API_IMAGE}"
      exit 2
    fi
  else
    log "WARNING: cosign not found on PATH — skipping signature pre-flight (functional smoke only)."
  fi

  log "Pulling ${PLATFORM_API_IMAGE}..."
  if ! docker pull "$PLATFORM_API_IMAGE"; then
    fail "docker pull failed for ${PLATFORM_API_IMAGE} (auth/network/size?). Retry with --local for a dev-only local build instead."
    exit 2
  fi
fi

export PLATFORM_API_IMAGE
log "platform-api image pinned to: ${PLATFORM_API_IMAGE}"

# ─── 1b. Refused start — a setting the image refuses ends it with exit code 1 ───
# The released image on its own, in Production, with WhatsApp:BaseUrl over plain http to a host that is not loopback:
# the Api refuses it while composing the host, before it needs Postgres or any other service. Only 1 passes, with a
# log that names the key and holds no "Unhandled exception": 139 (134 outside PID 1) is the abort() of an unhandled
# exception, 0 or a timeout a start that did not refuse (hosts-refused-start-exit-cleanly, discharging the
# aot-startup-failure-exit-code cell). The bound only stops a start that was not refused; the trap removes the
# container either way. REFUSED_START_TIMEOUT_SECONDS overrides the bound (the script tests shorten it).
REFUSED_START_TIMEOUT_SECONDS="${REFUSED_START_TIMEOUT_SECONDS:-120}"
log "Refused-start cell: ${PLATFORM_API_IMAGE} with an invalid WhatsApp:BaseUrl (expects exit 1)..."
REFUSED_START_EXIT_CODE=0
REFUSED_START_LOG="$(timeout "$REFUSED_START_TIMEOUT_SECONDS" docker run --rm --name "$REFUSED_START_CONTAINER" \
  -e ASPNETCORE_ENVIRONMENT=Production -e WhatsApp__BaseUrl=http://remote-host \
  "$PLATFORM_API_IMAGE" 2>&1)" || REFUSED_START_EXIT_CODE=$?
if [ "$REFUSED_START_EXIT_CODE" = "124" ]; then
  fail "platform-api did not exit within ${REFUSED_START_TIMEOUT_SECONDS}s on a refused start (expected exit 1)"
  printf '%s\n' "$REFUSED_START_LOG" | tail -n 40 >&2
  exit 1
fi
if [ "$REFUSED_START_EXIT_CODE" != "1" ]; then
  fail "platform-api exited with ${REFUSED_START_EXIT_CODE} on a refused start (expected 1)"
  printf '%s\n' "$REFUSED_START_LOG" | tail -n 40 >&2
  exit 1
fi
if ! printf '%s' "$REFUSED_START_LOG" | grep -q 'WhatsApp:BaseUrl'; then
  fail "platform-api exited 1 on a refused start but its log does not name WhatsApp:BaseUrl"
  printf '%s\n' "$REFUSED_START_LOG" | tail -n 40 >&2
  exit 1
fi
if printf '%s' "$REFUSED_START_LOG" | grep -q 'Unhandled exception'; then
  fail "platform-api exited 1 on a refused start but logged an unhandled exception"
  printf '%s\n' "$REFUSED_START_LOG" | tail -n 40 >&2
  exit 1
fi
log "Refused start OK (exit code 1, the log names WhatsApp:BaseUrl)."

# ─── 2. Bring up the minimal substrate (postgres, redis, platform-api) ──────

log "Starting smoke stack (postgres, redis, platform-api)..."
"${COMPOSE[@]}" up -d postgres redis platform-api

# ─── 3. Binary readiness — poll /health/ready, NEVER a sleep as pass/fail ───
# (ADR-0004 determinism fences: the fixed WAIT_TIMEOUT_SEC bound below is a
# diagnostic-only outer ceiling to stop CI from hanging forever on a truly
# wedged container; it never substitutes for the health signal itself. Each
# iteration polls the binary /health/ready result.)

API_BASE="http://localhost:5000"
WAIT_TIMEOUT_SEC="${WAIT_TIMEOUT_SEC:-180}"
WAIT_POLL_INTERVAL_SEC=2

log "Waiting on ${API_BASE}/health/ready (binary poll, outer diagnostic bound ${WAIT_TIMEOUT_SEC}s)..."
elapsed=0
ready=false
while [ "$elapsed" -lt "$WAIT_TIMEOUT_SEC" ]; do
  if curl -fsS -o /dev/null "${API_BASE}/health/ready"; then
    ready=true
    break
  fi
  sleep "$WAIT_POLL_INTERVAL_SEC"
  elapsed=$((elapsed + WAIT_POLL_INTERVAL_SEC))
done

if [ "$ready" != true ]; then
  fail "platform-api never reported /health/ready within the ${WAIT_TIMEOUT_SEC}s diagnostic bound"
  echo "--- docker compose ps ---" >&2
  "${COMPOSE[@]}" ps >&2 || true
  echo "--- platform-api logs (last 200 lines) ---" >&2
  "${COMPOSE[@]}" logs --tail=200 platform-api >&2 || true
  exit 3
fi
log "platform-api is ready."

# ─── 3b. Community-boot readiness CONTRACT (Verbara.Sdk.Pro/ADR-0017) ────────
# The demo substrate boots UNLICENSED (no Pro license mounted), so the Pro
# dialer stack's ready-tagged `dialer-engine` check is license-blocked. Post
# the 2.13.0-pro pin bump it settles Degraded (HTTP 200), not Unhealthy (503),
# which is why /health/ready above returned 2xx at all. A bare 200 is NOT
# enough: assert the exact consumed wire shape emitted by
# HealthReportJsonWriter — `checks.dialer-engine.status == "Degraded"` and a
# `description` starting with the stable `dialer license blocked:` prefix. We
# pin the PREFIX only; the reason suffix (NotLicensed / Revoked / Expired /
# GraceExhausted) is not part of the contract (design D2). Reuses the existing
# python3 stdlib json parse — no new tool dependency.
log "Asserting community-boot readiness contract on /health/ready (dialer-engine Degraded)..."
READY_BODY="$(curl -fsS "${API_BASE}/health/ready" 2>/dev/null || true)"
if [ -z "$READY_BODY" ]; then
  fail "could not fetch /health/ready body for the dialer-engine Degraded assertion"
  exit 1
fi
DIALER_CONTRACT="$(printf '%s' "$READY_BODY" | python3 -c "
import sys, json
d = json.load(sys.stdin)
e = d.get('checks', {}).get('dialer-engine')
if e is None:
    print('MISSING'); sys.exit(0)
status = e.get('status', '')
desc = e.get('description', '') or ''
if status != 'Degraded':
    print('STATUS:' + status); sys.exit(0)
if not desc.startswith('dialer license blocked:'):
    print('PREFIX:' + desc); sys.exit(0)
print('OK')
" 2>/dev/null || printf 'PARSE_ERROR')"

case "$DIALER_CONTRACT" in
  OK)
    log "Community-boot readiness contract OK (dialer-engine Degraded, 'dialer license blocked:' prefix present)." ;;
  MISSING)
    fail "/health/ready has no checks.dialer-engine entry — the Pro dialer readiness check is not registered (expected on a Postgres-configured community boot)"
    echo "Response body: ${READY_BODY}" >&2
    exit 1 ;;
  STATUS:*)
    fail "checks.dialer-engine.status is '${DIALER_CONTRACT#STATUS:}' — expected 'Degraded' (the 2.13.0-pro license-block-as-Degraded contract, Verbara.Sdk.Pro/ADR-0017)"
    echo "Response body: ${READY_BODY}" >&2
    exit 1 ;;
  PREFIX:*)
    fail "checks.dialer-engine.description '${DIALER_CONTRACT#PREFIX:}' does not start with 'dialer license blocked:' (cross-repo contract drift)"
    echo "Response body: ${READY_BODY}" >&2
    exit 1 ;;
  *)
    fail "could not parse checks.dialer-engine from /health/ready body"
    echo "Response body: ${READY_BODY}" >&2
    exit 1 ;;
esac

# ─── 4. The ONE end-to-end journey: setup -> login (touches Postgres) ───────

log "Running journey: POST /api/v1/setup ..."
SETUP_RESPONSE="$(curl -sS -w '\n%{http_code}' -X POST "${API_BASE}/api/v1/setup" \
  -H "Content-Type: application/json" \
  -d '{
    "email": "smoke-platform-admin@verbara.invalid",
    "password": "SmokePlatform2026!",
    "displayName": "Smoke Platform Admin",
    "platformName": "Verbara Smoke",
    "customerTenantId": "smoke",
    "customerName": "Smoke Tenant",
    "customerAdminEmail": "smoke-admin@verbara.invalid",
    "customerAdminPassword": "SmokeAdmin2026!",
    "customerAdminDisplayName": "Smoke Admin"
  }' 2>/dev/null || true)"
SETUP_HTTP_CODE="$(printf '%s' "$SETUP_RESPONSE" | tail -n1)"
SETUP_BODY="$(printf '%s' "$SETUP_RESPONSE" | sed '$d')"

if [ "$SETUP_HTTP_CODE" != "201" ]; then
  fail "POST /api/v1/setup returned HTTP ${SETUP_HTTP_CODE} (expected 201)"
  echo "Response body: ${SETUP_BODY}" >&2
  exit 1
fi
log "Setup OK (host tenant + customer tenant 'smoke' created in Postgres)."

log "Running journey: POST /api/v1/auth/login ..."
LOGIN_RESPONSE="$(curl -sS -w '\n%{http_code}' -X POST "${API_BASE}/api/v1/auth/login" \
  -H "Content-Type: application/json" \
  -d '{
    "tenantId": "smoke",
    "email": "smoke-admin@verbara.invalid",
    "password": "SmokeAdmin2026!"
  }' 2>/dev/null || true)"
LOGIN_HTTP_CODE="$(printf '%s' "$LOGIN_RESPONSE" | tail -n1)"
LOGIN_BODY="$(printf '%s' "$LOGIN_RESPONSE" | sed '$d')"

if [ "$LOGIN_HTTP_CODE" != "200" ]; then
  fail "POST /api/v1/auth/login returned HTTP ${LOGIN_HTTP_CODE} (expected 200)"
  echo "Response body: ${LOGIN_BODY}" >&2
  exit 1
fi

ACCESS_TOKEN="$(printf '%s' "$LOGIN_BODY" | python3 -c "import sys,json; print(json.load(sys.stdin).get('accessToken',''))" 2>/dev/null || true)"
if [ -z "$ACCESS_TOKEN" ]; then
  fail "login succeeded (HTTP 200) but response had no accessToken — contract drift?"
  echo "Response body: ${LOGIN_BODY}" >&2
  exit 1
fi

log "Login OK (JWT issued for the just-created Postgres-persisted user)."

# ─── 5. Graceful stop — the container's exit code, the only automatic check of the image's stop path ───
# tini is the container's PID 1 (since api-and-realtime-run-under-tini): it forwards the stop signal to the Api and
# exits with the Api's own code, so the code read here is still the Api's.
# Docker's default 10 s would read a slow stop as 137, so the bound is the chart's own
# terminationGracePeriodSeconds. Only 0 passes: 137 is a stop past the bound, anything else a stop
# that did not end clean. The trap's teardown runs afterwards, unchanged.
API_CONTAINER="$("${COMPOSE[@]}" ps -q platform-api)"
if [ -z "$API_CONTAINER" ]; then
  fail "no platform-api container left to stop"
  exit 1
fi
log "Stopping platform-api (bound ${STOP_TIMEOUT_SECONDS}s)..."
"${COMPOSE[@]}" stop --timeout "$STOP_TIMEOUT_SECONDS" platform-api >/dev/null 2>&1 || true
API_EXIT_CODE="$(docker inspect -f '{{.State.ExitCode}}' "$API_CONTAINER")"
if [ "$API_EXIT_CODE" != "0" ]; then
  fail "platform-api exited with ${API_EXIT_CODE} on a graceful stop (expected 0)"
  "${COMPOSE[@]}" logs --tail=40 platform-api >&2 || true
  exit 1
fi
log "Stop OK (platform-api exit code 0)."
log "=== SMOKE PASSED: released image boots, serves traffic, and round-trips Postgres ==="
exit 0
