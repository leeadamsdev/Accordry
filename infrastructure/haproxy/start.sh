#!/bin/sh
set -eu
umask 077

cd /var/lib/accordry/tls
if [ ! -e localhost.pem ]; then
    # Publish only a complete key pair, even if two startup checks race.
    (
        tmp=$(mktemp -d .new.XXXXXX)
        trap 'rm -f "$tmp/key" "$tmp/cert" "$tmp/bundle"; rmdir "$tmp"' EXIT
        openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc \
            -keyout "$tmp/key" -out "$tmp/cert" -days 365 -subj /CN=localhost \
            -addext 'subjectAltName=DNS:localhost,IP:127.0.0.1' \
            -addext 'basicConstraints=critical,CA:FALSE' \
            -addext 'keyUsage=critical,digitalSignature' \
            -addext 'extendedKeyUsage=serverAuth'
        cat "$tmp/cert" "$tmp/key" > "$tmp/bundle"
        ln "$tmp/bundle" localhost.pem || test -f localhost.pem
    )
fi

openssl verify -CAfile localhost.pem -check_ss_sig -purpose sslserver \
    -verify_hostname localhost -verify_ip 127.0.0.1 localhost.pem
exec docker-entrypoint.sh "$@"
