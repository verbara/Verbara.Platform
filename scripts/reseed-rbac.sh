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
# The connection string is --connection / -c, or else CONNECTION_STRING from the
# environment, or else the last CONNECTION_STRING line of .env.
#
# .env is read as text and never executed, so nothing in it is expanded:
#   CONNECTION_STRING='Host=...;Password=...'
# Without quotes or in double quotes the value works too, unless it holds a $, a
# backquote or a backslash, which a shell would have replaced: that is refused.
# A value made of other variables, such as ${POSTGRES_PASSWORD}, goes in the
# environment instead: export CONNECTION_STRING="...${POSTGRES_PASSWORD}..."
#
# Keep the output of --apply: it is the only record of what was added. Ctrl-C also
# ends a plain `tee`, so write to a file (>> reseed.log 2>&1) or use `tee -i -a`.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"

refuse_dotenv() {
  echo "Error: the CONNECTION_STRING line of .env $1." >&2
  echo "  .env is read as text, and its value is not shown because it can hold a password." >&2
  echo "  Write the whole value in single quotes, or export CONNECTION_STRING in the shell." >&2
  exit 1
}

# Sets CONNECTION_STRING from the last line of .env that assigns it, if there is one.
read_dotenv() {
  local LC_ALL=C line value="" quoted=""
  local assignment='^[[:space:]]*(export[[:space:]]+)?CONNECTION_STRING=[[:space:]]*(.*)$'
  local in_single="^'(.*)'([[:space:]]+#.*)?\$" in_double='^"(.*)"([[:space:]]+#.*)?$'
  local special='[$`\]' comment='[[:space:]]#'

  while IFS= read -r line || [[ -n "$line" ]]; do
    if [[ "${line%$'\r'}" =~ $assignment ]]; then
      value="${BASH_REMATCH[2]}"
    fi
  done < "${ROOT_DIR}/.env"
  value="${value%"${value##*[![:space:]]}"}"

  if [[ "$value" =~ $in_single ]]; then
    value="${BASH_REMATCH[1]}"
    quoted=single
  elif [[ "$value" =~ $in_double ]]; then
    value="${BASH_REMATCH[1]}"
    quoted=double
  elif [[ "$value" == [\'\"]* ]]; then
    refuse_dotenv "opens a quote that does not close at its end"
  elif [[ "$value" =~ $comment ]]; then
    refuse_dotenv "holds a # after a space and has no quotes"
  fi

  # Single quotes keep everything, unless the value closes them in the middle to join another piece.
  if [[ "$value" =~ $special ]] && [[ "$quoted" != single || "$value" == *\'* ]]; then
    refuse_dotenv "holds a \$, a backquote or a backslash outside single quotes"
  fi
  CONNECTION_STRING="$value"
}

# Help, no arguments and a connection given as an argument need no CONNECTION_STRING.
NEEDS_CONN=true
[[ $# -gt 0 ]] || NEEDS_CONN=false
for arg in "$@"; do
  case "$arg" in
    --help|-h|--connection|-c) NEEDS_CONN=false; break ;;
  esac
done

# A value that is already set wins over .env.
if [[ "$NEEDS_CONN" == "true" && -z "${CONNECTION_STRING:-}" ]]; then
  if [[ -f "${ROOT_DIR}/.env" ]]; then
    read_dotenv
  fi
  if [[ -z "${CONNECTION_STRING:-}" ]]; then
    echo "Error: CONNECTION_STRING env var required (or pass --connection)." >&2
    echo "  Example: 'Host=localhost;Database=asterisk_platform;Username=postgres;Password=postgres'" >&2
    exit 1
  fi
  export CONNECTION_STRING
fi

cd "${ROOT_DIR}"
exec dotnet run --project tools/RbacReseed -- "$@"
