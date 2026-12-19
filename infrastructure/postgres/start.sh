#!/usr/bin/env bash
set -euo pipefail

require_recovery() {
    echo "Incomplete database initialisation. Recover the matching database and credential volumes." >&2
    exit 1
}

if [[ -s "$PGDATA/PG_VERSION" ]]; then
    if [[ ! -f "$PGDATA/.accordry-initialised" || ! -s /tmp/accordry-api/password || ! -s /tmp/accordry-migrator/password ]]; then
        require_recovery
    fi
    if [[ -f "$PGDATA/.accordry-worker" ]]; then
        [[ -s /tmp/accordry-worker/password ]] || require_recovery
    elif [[ -e /tmp/accordry-worker/password || -e /tmp/accordry-worker/password.new ]]; then
        require_recovery
    elif [[ ${1:-} == postgres ]]; then
        # Existing clusters skip initdb. Upgrade through the private socket before TCP readiness.
        pg_ctl -w -o "-c listen_addresses=''" start
        trap 'pg_ctl -m fast -w stop' EXIT
        /docker-entrypoint-initdb.d/10-provision.sh --worker-only
        pg_ctl -m fast -w stop
        trap - EXIT
    fi
elif [[ -e /tmp/accordry-api/password || -e /tmp/accordry-migrator/password ||
        -e /tmp/accordry-worker/password || -e /tmp/accordry-worker/password.new ]]; then
    # A missing data volume must not trigger initdb against surviving credentials.
    require_recovery
else
    # Administrative access stays on the private Unix socket after initialisation.
    POSTGRES_PASSWORD="$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')"
    [[ ${#POSTGRES_PASSWORD} == 64 ]]
    export POSTGRES_PASSWORD
fi

exec docker-entrypoint.sh "$@"
