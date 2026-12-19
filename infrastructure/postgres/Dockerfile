FROM postgres:19.0-alpine3.25@sha256:6b82e2d3451fb17269ec8993e3aaad8e02f8d729c8c207a0a3cb83a3e938b6b8

# Remove alongside the HAProxy workaround when the base image includes CVE-2026-124747's fix.
# Starting as postgres also removes the need for the upstream root-only gosu helper.
RUN apk add --no-cache --upgrade busybox=1.38.0-r13 busybox-binsh=1.38.0-r13 ssl_client=1.38.0-r13 \
    && rm /usr/local/bin/gosu
COPY --chmod=0555 start.sh /usr/local/bin/start-accordry
COPY --chmod=0555 provision.sh /docker-entrypoint-initdb.d/10-provision.sh
USER postgres
RUN mkdir -p /tmp/accordry-api /tmp/accordry-migrator /tmp/accordry-worker
ENTRYPOINT ["start-accordry"]
CMD ["postgres"]
