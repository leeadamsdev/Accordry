#!/usr/bin/env bash
set -euo pipefail
umask 077

# Keep both passwords with the node. Only the worker's copy leaves this volume.
credentials=/var/lib/rabbitmq
ensure_password() {
    local file="$1" marker="$2"
    if [[ ! -e "$file" && ! -e "$marker" ]]; then
        od -An -N32 -tx1 /dev/urandom | tr -d ' \n' > "$file.new"
        grep -Eq '^[0-9a-f]{64}$' "$file.new"
        mv "$file.new" "$file"
    fi
    if [[ ! -s "$file" || $(wc -c < "$file") != 64 ]] || ! grep -Eq '^[0-9a-f]{64}$' "$file"; then
        echo 'Missing or invalid RabbitMQ credential. Recover the original node volume.' >&2
        exit 1
    fi
}

ensure_password "$credentials/password" "$credentials/mnesia"
ensure_password "$credentials/worker-password" "$credentials/.accordry-worker"
touch "$credentials/.accordry-worker"
cp "$credentials/worker-password" /run/credentials/password.new
chmod 0640 /run/credentials/password.new
mv /run/credentials/password.new /run/credentials/password

# Import on each boot so existing nodes get the same grants as fresh ones.
bootstrap_hash="$(rabbitmqctl -q hash_password < "$credentials/password")"
worker_hash="$(rabbitmqctl -q hash_password < "$credentials/worker-password")"
cat > /tmp/definitions.json <<EOF
{
  "vhosts": [{"name":"accordry"}],
  "users": [
    {"name":"accordry","password_hash":"$bootstrap_hash","tags":[]},
    {"name":"accordry_worker","password_hash":"$worker_hash","tags":[]}
  ],
  "permissions": [
    {"user":"accordry","vhost":"accordry","configure":"^$","read":"^$","write":"^$"},
    {"user":"accordry_worker","vhost":"accordry","configure":"^accordry[.](delivery|dead)[.]v1$","read":"^accordry[.]delivery[.]v1$","write":"^amq[.]default$"}
  ]
}
EOF

cat > "$RABBITMQ_CONFIG_FILE" <<EOF
log.console = true
definitions.import_backend = local_filesystem
definitions.local.path = /tmp/definitions.json
EOF
exec rabbitmq-server
