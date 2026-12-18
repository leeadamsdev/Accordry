#!/usr/bin/env bash
set -euo pipefail
umask 077

# Keep the bootstrap password with the node it belongs to. RabbitMQ only creates
# the default user when initialising a fresh database.
credential=/var/lib/rabbitmq/password
if [[ ! -e "$credential" && ! -e /var/lib/rabbitmq/mnesia ]]; then
    od -An -N32 -tx1 /dev/urandom | tr -d ' \n' > "$credential.new"
    grep -Eq '^[0-9a-f]{64}$' "$credential.new"
    mv "$credential.new" "$credential"
fi

if [[ ! -s "$credential" || $(wc -c < "$credential") != 64 ]] || ! grep -Eq '^[0-9a-f]{64}$' "$credential"; then
    echo 'Missing or invalid RabbitMQ credential. Recover the original node volume.' >&2
    exit 1
fi

cat > "$RABBITMQ_CONFIG_FILE" <<EOF
log.console = true
default_vhost = accordry
default_user = accordry
default_pass = $(< "$credential")
default_user_tags.administrator = false
default_permissions.configure = ^$
default_permissions.read = ^$
default_permissions.write = ^$
EOF
exec rabbitmq-server
