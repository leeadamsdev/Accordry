#!/usr/bin/env bash
set -euo pipefail

# Called only during initdb. Each client mounts just its own credential volume, read-only.
create_login() {
    local role="$1" directory="$2" password
    mkdir -p "$directory"
    password="$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')"
    [[ ${#password} == 64 ]]
    printf '%s\n%s\n' "$password" "$password" |
        createuser --username "$POSTGRES_USER" --pwprompt --no-superuser --no-createdb --no-createrole "$role"
    printf '%s\n' "$password" > "$directory/password"
    chmod 0444 "$directory/password"
}

create_login accordry_migrator /tmp/accordry-migrator
create_login accordry_api /tmp/accordry-api
createdb --username "$POSTGRES_USER" --owner accordry_migrator accordry
touch "$PGDATA/.accordry-initialised"
