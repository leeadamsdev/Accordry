#!/bin/sh
set -eu
umask 077

credential=/run/credentials/password
if [ ! -e "$credential" ]; then
    od -An -N32 -tx1 /dev/urandom | tr -d ' \n' > "$credential.new"
    grep -Eq '^[0-9a-f]{64}$' "$credential.new"
    mv "$credential.new" "$credential"
fi

if [ "$(wc -c < "$credential")" -ne 64 ] || ! grep -Eq '^[0-9a-f]{64}$' "$credential"; then
    echo 'Invalid Redis credential.' >&2
    exit 1
fi
# Apply group access to existing volumes on upgrade as well as fresh ones.
chmod 0710 /run/credentials
chmod 0640 "$credential"
hash=$(sha256sum "$credential")
cat > /data/users.acl <<EOF
user default reset
user accordry reset on #${hash%% *} ~accordry:session:* ~accordry:limit:* \
    +ping +echo +time +eval +evalsha +script|load \
    +get +set +del +unlink +incr +pttl +pexpire +hgetall +hget +hsetex +hdel
EOF
exec redis-server /etc/redis.conf
