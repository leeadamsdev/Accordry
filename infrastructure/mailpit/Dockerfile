FROM axllent/mailpit:v1.35.1@sha256:1f1a10999bb1ff72519f4d2693b1e08d878dd90f3beeb6abb5ecf1889f960721

# Remove this layer when the upstream image includes the BusyBox fix for CVE-2026-124747.
RUN apk add --no-cache --upgrade busybox=1.38.0-r13 busybox-binsh=1.38.0-r13 ssl_client=1.38.0-r13
USER 65532
