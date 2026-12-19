FROM rabbitmq:4.4.2-alpine@sha256:7238c0fb55d0f18f338b675113e8d09222a2bf9749cd3bccc74e88a8fae99151

# Remove this upgrade when the upstream image includes the BusyBox fix for CVE-2026-124747.
RUN apk add --no-cache --upgrade busybox=1.38.0-r13 busybox-binsh=1.38.0-r13 ssl_client=1.38.0-r13
# Drop the image's remote guest override and unused Prometheus listener.
RUN rm /etc/rabbitmq/conf.d/10-defaults.conf /etc/rabbitmq/enabled_plugins
RUN mkdir -m 0710 /run/credentials && chown rabbitmq:rabbitmq /run/credentials
COPY --chmod=0555 start.sh /usr/local/bin/start-rabbitmq
ENV RABBITMQ_CONFIG_FILE=/tmp/rabbitmq.conf
USER rabbitmq
ENTRYPOINT ["start-rabbitmq"]
