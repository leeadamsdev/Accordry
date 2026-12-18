FROM haproxy:3.4.9-alpine@sha256:8f7c50f006092838b784e8a959072202bcff7b79291074134d46d12859b5e66b

# Remove this layer when the upstream image includes the BusyBox fix for CVE-2026-124747.
USER root
RUN apk add --no-cache --upgrade busybox=1.38.0-r13 busybox-binsh=1.38.0-r13 ssl_client=1.38.0-r13
RUN apk add --no-cache openssl=3.5.10-r0 \
    && mkdir -p /var/lib/accordry/tls \
    && chmod 0700 /var/lib/accordry/tls \
    && chown haproxy:haproxy /var/lib/accordry/tls
COPY --chmod=0555 start.sh /usr/local/bin/start-proxy
USER haproxy
ENTRYPOINT ["start-proxy"]
CMD ["haproxy", "-f", "/usr/local/etc/haproxy/haproxy.cfg"]
