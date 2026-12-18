FROM redis:8.12.2-alpine3.23@sha256:7c001f908c1ff6b7cb87fabf75dce17abea4de0f4a4a1e26d94a43a7c2a4ddb2

# Remove this upgrade when the upstream image includes the BusyBox fix for CVE-2026-124747.
RUN apk add --no-cache --upgrade busybox=1.37.0-r34 busybox-binsh=1.37.0-r34 ssl_client=1.37.0-r34
RUN mkdir -m 0700 /run/credentials && chown redis:redis /run/credentials
COPY --chmod=0555 start.sh /usr/local/bin/start-redis
COPY redis.conf /etc/redis.conf
USER redis
ENTRYPOINT ["start-redis"]
