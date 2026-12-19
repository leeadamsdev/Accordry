#!/usr/bin/env bash
set -euo pipefail

# Each client mounts just its own credential volume, read-only.
create_login() {
    local role="$1" directory="$2" password
    mkdir -p "$directory"
    password="$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')"
    [[ ${#password} == 64 ]]
    printf '%s\n' "$password" > "$directory/password.new"
    chmod 0444 "$directory/password.new"
    printf '%s\n%s\n' "$password" "$password" |
        createuser --username "${POSTGRES_USER:-postgres}" --pwprompt --no-superuser --no-createdb --no-createrole "$role"
    mv "$directory/password.new" "$directory/password"
}

create_login accordry_worker /tmp/accordry-worker
touch "$PGDATA/.accordry-worker"
if [[ ${1:-} == --worker-only ]]; then
    exit 0
fi

create_login accordry_migrator /tmp/accordry-migrator
create_login accordry_api /tmp/accordry-api
createdb --username "$POSTGRES_USER" --owner accordry_migrator accordry
touch "$PGDATA/.accordry-initialised"
