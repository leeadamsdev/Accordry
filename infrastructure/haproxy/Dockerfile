FROM haproxy:3.4.9-alpine@sha256:8f7c50f006092838b784e8a959072202bcff7b79291074134d46d12859b5e66b

# Remove this layer when the upstream image includes the BusyBox fix for CVE-2026-124747.
USER root
RUN apk add --no-cache --upgrade busybox=1.38.0-r13 busybox-binsh=1.38.0-r13 ssl_client=1.38.0-r13
USER haproxy
