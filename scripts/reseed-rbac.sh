#!/usr/bin/env bash
# Convenience wrapper over the RbacReseed CLI tool (Platform/ADR-0037).
#
# After an upgrade, adds to the Platform Admin roles that already exist the
# permissions that their template gained. Without --apply it only shows what it
# would add. Start the new version of the platform first.
#
# Usage:
#   ./scripts/reseed-rbac.sh --all                              # preview
#   ./scripts/reseed-rbac.sh --all --apply                      # write
#   ./scripts/reseed-rbac.sh --tenants tenant-a,tenant-b --apply
#   ./scripts/reseed-rbac.sh --all --apply --only perm-a,perm-b # limit the permissions
#   ./scripts/reseed-rbac.sh --help                             # every option
#
# Reads CONNECTION_STRING from the environment, or else from .env if present. The
# CLI also accepts --connection / -c overrides which are forwarded to the tool.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"

# A value that is already set wins over .env. Only this variable is exported: the
# build that `dotnet run` starts reads environment variables as properties.
GIVEN_CONNECTION_STRING="${CONNECTION_STRING:-}"
if [[ -f "${ROOT_DIR}/.env" ]]; then
  # shellcheck disable=SC1091
  source "${ROOT_DIR}/.env"
fi
CONNECTION_STRING="${GIVEN_CONNECTION_STRING:-${CONNECTION_STRING:-}}"
export CONNECTION_STRING

# Skip the connection guard for help/no-args paths so usage is always printable.
NEEDS_CONN=true
for arg in "$@"; do
  case "$arg" in
    --help|-h) NEEDS_CONN=false; break ;;
  esac
done

if [[ "$NEEDS_CONN" == "true" ]] && [[ -z "${CONNECTION_STRING:-}" ]] \
   && ! [[ "$*" == *"--connection"* || "$*" == *"-c "* ]]; then
  echo "Error: CONNECTION_STRING env var required (or pass --connection)." >&2
  echo "  Example: 'Host=localhost;Database=asterisk_platform;Username=postgres;Password=postgres'" >&2
  exit 1
fi

cd "${ROOT_DIR}"
exec dotnet run --project tools/RbacReseed -- "$@"
