#!/bin/sh
# Stops a stack before its services start when a setting holds a character their connection strings cannot carry.
#
# Compose pastes a variable's value into the text around it and cannot escape it. Most settings stay out of the
# connection strings (the services read PGUSER and PGPASSWORD as given), but two cannot:
#   - POSTGRES_DB is the Npgsql string's Database="...", where a " ends the value early.
#   - REDIS_PASSWORD is the Redis string's ,password=..., where a , ends the value and starts another option, and a
#     leading or trailing space or tab is dropped.
# Without this check the Api, realtime and mail services start and then fail to connect, with errors that do not
# name the setting. The stacks run this file as a one-shot service the others wait for
# (condition: service_completed_successfully); scripts/check-compose-postgres-password.py keeps them wired to it.
# It never prints REDIS_PASSWORD.
#
# Exit codes: 0 every setting can be carried, 1 at least one cannot (one line per setting on stderr).

failed=0
refuse() {
    printf 'check-connection-settings: %s\n' "$1" >&2
    failed=1
}

tab=$(printf '\t')

case "${POSTGRES_DB-}" in
    *'"'*)
        refuse "POSTGRES_DB '$POSTGRES_DB' holds a \", which ends the Database value in the services' connection strings; choose a database name without \" (Postgres creates the database from POSTGRES_DB only on the first start, with an empty data volume)" ;;
esac

case "${REDIS_PASSWORD-}" in
    *,*)
        refuse "REDIS_PASSWORD holds a comma, which ends the password in the services' Redis connection strings; choose a Redis password without a comma" ;;
esac
case "${REDIS_PASSWORD-}" in
    " "*|*" "|"$tab"*|*"$tab")
        refuse "REDIS_PASSWORD starts or ends with a space or tab, which the services' Redis connection strings drop; remove it" ;;
esac

if [ "$failed" -ne 0 ]; then
    exit 1
fi
echo "check-connection-settings: POSTGRES_DB and REDIS_PASSWORD fit the services' connection strings"
