#!/bin/sh
# verbara-quickstart.sh — one-command verified Verbara Platform deploy for
# docker-compose customers (cosign pre-flight convenience wrapper, Pro/ADR-0011).
#
# Workflow:
#   1. Fetch the Verbara cosign public key (https://verbara.io/keys/cosign.pub)
#      and the release ledger, verbara-website's data/authorized-digests.json,
#      from its public GitHub copy (the source release.yml's notes cite).
#      Licences issued since 2026-10-03 carry no image digests
#      (verbara-meta/PDR-0003), so the ledger and the signature are the record.
#   2. Take the api and realtime manifest-list digests of the requested Platform
#      version from the ledger, each by its image_ref, and cosign-verify both.
#   3. Resolve the Web console's digest from the registry for its own version
#      (Web releases follow their own line, vX.Y.Z-web), cosign-verified with
#      the same key.
#   4. Generate docker-compose.verified.<version>.yml with the api and web
#      images pinned by those digests. The script starts nothing: it prints the
#      `docker compose` commands to run once you have reviewed the file.
#
# The ledger only says which digest to look for; the cosign signature is the
# check. A digest that does not verify stops the script before any file is
# written.
#
# Usage:
#   ./verbara-quickstart.sh <platform-version> [<web-version>]
#   ./verbara-quickstart.sh v2.44.0                 # Web defaults to WEB_VERSION_DEFAULT below
#   ./verbara-quickstart.sh v2.44.0 v3.33.0-web
#
# Requirements:
#   - cosign, docker (with compose plugin), curl, jq.
#
# Exit codes: 1 usage, 2 missing tool, 3 template not found, 4 no single ledger
# entry for an image, 5 the key or the ledger cannot be fetched, 6 a signature
# does not verify or the registry does not resolve an image.
#
# This script is convenience — power users may prefer to run the steps manually
# (./verbara-verify-image.sh + manual edit of docker-compose.verified.yml).

set -e

# The Web console release this script pairs with the Platform version when no
# second argument is given. It follows PLATFORM_WEB_TAG in
# docker/.env.reference-smb.example (scripts/check-smb-pins.py fails CI when the
# two differ), so the pin bump that moves the Web release moves this too.
WEB_VERSION_DEFAULT="v3.33.0-web"

# The sources. The overrides exist for mirrors and for the script's own tests
# (scripts/tests/test_verbara_quickstart.py); any curl URL works, file:// too.
DIGESTS_URL="${VERBARA_DIGESTS_URL:-https://raw.githubusercontent.com/verbara/verbara-website/main/data/authorized-digests.json}"
COSIGN_KEY_URL="${VERBARA_COSIGN_KEY_URL:-https://verbara.io/keys/cosign.pub}"

REPO="ghcr.io/verbara/platform"

usage() {
  echo "Usage: $0 <platform-version> [<web-version>]" >&2
  echo "Example: $0 v2.44.0            (Web ${WEB_VERSION_DEFAULT})" >&2
  echo "Example: $0 v2.44.0 v3.33.0-web" >&2
}

# vX.Y.Z with digits only.
is_release_tag() {
  case "$1" in
    v[0-9]*.[0-9]*.[0-9]*)
      case "${1#v}" in
        *[!0-9.]*|*..*|.*|*.) return 1 ;;
      esac
      [ "$(printf '%s' "$1" | tr -cd . | wc -c)" -eq 2 ]
      ;;
    *) return 1 ;;
  esac
}

VERSION="${1:-}"
WEB_VERSION="${2:-$WEB_VERSION_DEFAULT}"
if [ -z "$VERSION" ] || [ $# -gt 2 ]; then
  usage
  exit 1
fi
if ! is_release_tag "$VERSION"; then
  echo "Error: '${VERSION}' is not a Platform release tag (vX.Y.Z)." >&2
  usage
  exit 1
fi
if [ "${WEB_VERSION%-web}" = "$WEB_VERSION" ] || ! is_release_tag "${WEB_VERSION%-web}"; then
  echo "Error: '${WEB_VERSION}' is not a Web release tag (vX.Y.Z-web)." >&2
  usage
  exit 1
fi

for cmd in cosign docker curl jq; do
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "Error: $cmd not found on PATH." >&2
    exit 2
  fi
done

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
TEMPLATE="${SCRIPT_DIR}/docker-compose.verified.yml"
if [ ! -f "$TEMPLATE" ]; then
  echo "Error: template not found at $TEMPLATE" >&2
  echo "This script must live in the same directory as docker-compose.verified.yml." >&2
  exit 3
fi

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
trap 'exit 130' INT TERM

KEY="${WORK}/cosign.pub"
echo "Fetching the cosign public key from ${COSIGN_KEY_URL} ..."
if ! curl -fsSL "$COSIGN_KEY_URL" -o "$KEY"; then
  echo "Error: could not fetch the cosign public key from ${COSIGN_KEY_URL}." >&2
  exit 5
fi
if ! grep -q -- '-----BEGIN PUBLIC KEY-----' "$KEY"; then
  echo "Error: ${COSIGN_KEY_URL} did not return a PEM public key." >&2
  exit 5
fi

LEDGER="${WORK}/authorized-digests.json"
echo "Fetching authorized digests from ${DIGESTS_URL} ..."
if ! curl -fsSL "$DIGESTS_URL" -o "$LEDGER" || ! jq -e '.current | type == "array"' "$LEDGER" >/dev/null 2>&1; then
  echo "Error: could not fetch a release ledger (a JSON object with a 'current' list) from ${DIGESTS_URL}." >&2
  exit 5
fi

# The one manifest-list digest the ledger records for <image>:<VERSION>. The
# ledger holds one entry per image per version (api and realtime), so an entry
# is chosen by its image_ref, never by its position.
ledger_digest() {
  ref="${REPO}/$1:${VERSION}"
  digests="$(jq -r --arg r "$ref" \
    '[.current[] | select(.image_ref == $r) | .manifest_list_digest] | unique | .[]' "$LEDGER")"
  count="$(printf '%s' "$digests" | grep -c '^' || true)"
  if [ "$count" -ne 1 ]; then
    echo "Error: ${DIGESTS_URL} lists ${count} digests for ${ref}; expected exactly one." >&2
    echo "Versions with an api entry:" >&2
    jq -r --arg p "${REPO}/api:" '.current[] | select(.image_ref | startswith($p)) | .platform_version' "$LEDGER" \
      | sed 's/^/  /' >&2
    exit 4
  fi
  if ! printf '%s' "$digests" | grep -qx 'sha256:[0-9a-f]\{64\}'; then
    echo "Error: the ledger's digest for ${ref} is not a sha256 digest: ${digests}" >&2
    exit 4
  fi
  printf '%s' "$digests"
}

# Verifies <ref> against the key and prints the one manifest digest the
# signature covers. The tlog flag is required because the release workflow
# signs with --tlog-upload=false; the signature itself is checked against the key.
verified_digest() {
  out="${WORK}/verify.json"
  if ! cosign verify --key "$KEY" --insecure-ignore-tlog "$1" > "$out"; then
    echo "Error: the signature of $1 does not verify against ${COSIGN_KEY_URL} (or the registry does not resolve it)." >&2
    exit 6
  fi
  d="$(jq -r '[.[].critical.image."docker-manifest-digest"] | unique | if length == 1 then .[0] else "" end' "$out")"
  if ! printf '%s' "$d" | grep -qx 'sha256:[0-9a-f]\{64\}'; then
    echo "Error: cosign did not report one manifest digest for $1." >&2
    exit 6
  fi
  printf '%s' "$d"
}

# Verifies <repo>@<digest> and checks the signature covers that digest.
verify_pinned() {
  got="$(verified_digest "$1@$2")"
  if [ "$got" != "$2" ]; then
    echo "Error: the signature verified for $1@$2 covers ${got}." >&2
    exit 6
  fi
}

API_DIGEST="$(ledger_digest api)"
REALTIME_DIGEST="$(ledger_digest realtime)"

echo "Verifying ${REPO}/api@${API_DIGEST} ..."
verify_pinned "${REPO}/api" "$API_DIGEST"
echo "Verifying ${REPO}/realtime@${REALTIME_DIGEST} ..."
verify_pinned "${REPO}/realtime" "$REALTIME_DIGEST"

# The ledger has no Web entries: Web releases follow their own version line.
# Resolve the tag's digest through cosign (it verifies the signature on the
# digest the tag points to now), then verify that digest pinned, as for the Api.
echo "Resolving and verifying ${REPO}/web:${WEB_VERSION} ..."
WEB_DIGEST="$(verified_digest "${REPO}/web:${WEB_VERSION}")"
verify_pinned "${REPO}/web" "$WEB_DIGEST"

API_PINNED_REF="${REPO}/api@${API_DIGEST}"
WEB_PINNED_REF="${REPO}/web@${WEB_DIGEST}"

GENERATED="${SCRIPT_DIR}/docker-compose.verified.${VERSION}.yml"
echo "Generating ${GENERATED} ..."

# THREE substitutions, anchored on the template's literal sentinels:
#   1. image: line for the API service (digest-pinned image reference)
#   2. IMAGE_DIGEST env var (the running image's digest, for Pro, Pro/ADR-0011;
#      Pro can't self-discover the running image's digest from inside the
#      container — operator-side env var is the canonical wiring)
#   3. image: line for the Web service (digest-pinned, verified above)
sed \
  -e "s|${REPO}/api@sha256:REPLACE_WITH_MANIFEST_LIST_DIGEST|${API_PINNED_REF}|g" \
  -e "s|IMAGE_DIGEST: sha256:REPLACE_WITH_MANIFEST_LIST_DIGEST|IMAGE_DIGEST: ${API_DIGEST}|g" \
  -e "s|${REPO}/web@sha256:REPLACE_WITH_WEB_MANIFEST_LIST_DIGEST|${WEB_PINNED_REF}|g" \
  "$TEMPLATE" > "${WORK}/generated.yml"
if grep -q '^[^#]*REPLACE_WITH' "${WORK}/generated.yml"; then
  echo "Error: the template still holds a REPLACE_WITH sentinel after substitution; no file written." >&2
  exit 3
fi
mv "${WORK}/generated.yml" "$GENERATED"

echo ""
echo "Verified against ${COSIGN_KEY_URL}:"
echo "  api       ${VERSION}  ${API_DIGEST}"
echo "  realtime  ${VERSION}  ${REALTIME_DIGEST}"
echo "  web       ${WEB_VERSION}  ${WEB_DIGEST}"
echo "The generated file runs api and web. A stack that adds the realtime service"
echo "pins it as ${REPO}/realtime@${REALTIME_DIGEST}."
echo ""
echo "Generated docker-compose file: ${GENERATED}"
echo ""
echo "Next steps:"
echo "  1. Place your Verbara Pro license file at: ${SCRIPT_DIR}/license.lic"
echo "  2. Copy ${SCRIPT_DIR}/.env.verified.example to ${SCRIPT_DIR}/.env and fill it in."
echo "     Compose refuses to start the stack, and names the setting, without:"
echo "       SERVICE_KEY            generate it: openssl rand -hex 32"
echo "       CORS_ORIGINS           the address of the console, e.g. https://contact.example.com"
echo "       ASTERISK_AMI_HOSTNAME  your Asterisk, with its ASTERISK_AMI_USERNAME and"
echo "                              ASTERISK_AMI_PASSWORD; leave it empty for no telephony"
echo "     An .env from an earlier version needs the lines it does not have yet."
echo "  3. Review ${GENERATED} (especially environment vars + volume mounts)"
echo "  4. Bring up the stack:"
echo "       docker compose -f ${GENERATED} pull"
echo "       docker compose -f ${GENERATED} up -d"
echo ""
echo "If the deploy fails with 'no matching manifest', the registry rotated"
echo "the digest behind your version tag. Re-run this script to refresh."
