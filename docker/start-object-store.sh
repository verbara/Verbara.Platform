#!/bin/sh
# Entry point of the bundled object store (service `minio`, profile `s3`) in docker-compose.full.yml,
# docker-compose.production.yml and docker-compose.reference-smb.yml.
#
# It refuses to start without a root password of the operator's own, creates the bucket the Api writes to, and
# hands over to the image's entry point with the command the compose file sets. The password is checked here and not
# with `${MINIO_ROOT_PASSWORD:?}` in the compose file, because Compose evaluates that for services of an inactive
# profile too: a stack started without the store would stop asking for its password.
#
# Usage, run by the compose files: start-object-store.sh server <data directory> [server flags]
set -eu

refuse() {
    echo "object store: $1 See docs/operations/bundled-object-store.md." >&2
    exit 1
}

password=${MINIO_ROOT_PASSWORD:-}
[ -n "$password" ] || refuse "MINIO_ROOT_PASSWORD is empty. Set it to a password of your own (openssl rand -hex 32)."
[ "$password" != minioadmin ] || refuse "MINIO_ROOT_PASSWORD is the public default. Set a password of your own (openssl rand -hex 32)."
[ "${#password}" -ge 8 ] || refuse "MINIO_ROOT_PASSWORD is shorter than 8 characters."

bucket=${S3_BUCKET:-media}
case $bucket in
    *[!a-z0-9.-]* | [!a-z0-9]* | *[!a-z0-9] | *..*) bucket_ok=no ;;
    *) bucket_ok=yes ;;
esac
if [ "$bucket_ok" = no ] || [ "${#bucket}" -lt 3 ] || [ "${#bucket}" -gt 63 ]; then
    refuse "S3_BUCKET '$bucket' is not a bucket name (3 to 63 lowercase letters, digits, dots and hyphens)."
fi

# On a single drive a bucket is a directory of the data directory; one that exists is left as it is.
mkdir -p "$2/$bucket"

exec docker-entrypoint.sh "$@"
