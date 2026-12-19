# Delivery worker

[Start the stack](Infrastructure.md) and check `docker compose logs --tail 30 worker`. The worker logs `Delivery worker ready` after checking the outbox, declaring both queues and registering its consumer. API readiness is independent of RabbitMQ.

If a request returned 202 but no mail arrived, check [eligibility and cooldowns](Api.md#throttling-and-outages), then [inspect delivery failures](#inspect-and-recover). Worker readiness does not test SMTP or decrypt queued mail. The API switches control requests only. Workers continue processing queued mail when the switches are off.

## Handoff

1. Stage account mail with [AccountEmail.Enqueue](../src/Accordry.Persistence/Messaging/AccountEmail.cs) on the business write's `AccordryDbContext`. Commit both before reporting acceptance. `DeliveryOutbox.Enqueue(id, expiresAt)` alone records a receipt-only delivery. Reusing a delivery ID violates the primary key. Reconcile an uncertain commit before retrying.
2. A worker claims due work in PostgreSQL for 30 seconds. It publishes a persistent message to `accordry.delivery.v1` through the default exchange with mandatory routing and publisher confirms. Only the current claim can record the publish outcome.
3. The consumer checks the envelope and the database record. It atomically records receipt before acknowledging. An acknowledgement lost after commit causes harmless redelivery. Receipt can win before the publisher records its confirmation.

The v1 message is at most 256 bytes of UTF-8 JSON. Set `ContentType` to `application/json` and AMQP `MessageId` to the lowercase hyphenated delivery UUID. The consumer rejects duplicate or unknown fields.

```json
{"version":1,"deliveryId":"0194fb65-b89c-75cb-a781-76d45fbed138"}
```

Keep addresses, tokens and business data out of messages. Use a new queue for an incompatible format and drain the old version before retiring its consumers.

Both queues are durable quorum queues on one local RabbitMQ node. Publisher and consumer connections are separate so [resource alarms](https://www.rabbitmq.com/docs/alarms) can pause publication while consumers drain the queue.

| State | Recovery |
| --- | --- |
| `Pending` | Awaiting publication. A negative confirm or mandatory return schedules another attempt with exponential delay from 1 to 64 seconds plus jitter. |
| `Publishing` | A process crash or uncertain publish leaves a timed claim. Another worker can reclaim it after expiry. |
| `Published` | RabbitMQ confirmed publication. Without receipt after two minutes, another attempt uses the same ID. |
| `Ready` | Receipt is durable. Duplicate messages leave the original receipt unchanged. |
| `Failed` | Eight attempts exhausted without receipt. A valid late receipt can still win before expiry. |
| `Expired` | The deadline passed before receipt. No further publication or replay. |

## Account email

The outbox stores the email kind alongside the encrypted payload. The protection purpose binds the payload to its kind and delivery ID. A legacy email with no kind uses the original `Verification.v1` purpose. RabbitMQ still carries only the version and ID.

| Kind | Submission and replay rules |
| --- | --- |
| `Verification` | Delivery ID must match the pending verification. Registration or resend commits both records together. |
| `PasswordReset` | Delivery ID must match the pending reset. `PasswordResetRequests.TryQueueAsync` commits the replacement, audit event and encrypted email together. The database enforces a 60-second cooldown even after Redis restarts. |
| `PasswordChanged` | A token-free notification queued in the reset transaction. It remains eligible for 24 hours independently of the consumed request. |

Every kind requires a durable broker receipt before SMTP submission. The delivery deadline applies to both submission and replay. Duplicate broker deliveries cannot reset SMTP state. A failed notification does not undo a completed reset.

Compose captures up to 100 messages at [127.0.0.1:8025](http://127.0.0.1:8025). The inbox is unauthenticated and visible to other local users. Use synthetic data only. HAProxy strips cookies, SMTP stays internal and Mailpit has no internet route. Recreating Mailpit discards the inbox. `ACCORDRY_PUBLIC_ORIGIN` overrides the default API HTTPS origin in links. Follow the [API redemption steps](Api.md#redeem-an-email-link) to test without a frontend.

For an external relay, supply worker settings directly and provision network access to that relay. The default Compose worker has only internal networks.

| Worker variable | Configuration |
| --- | --- |
| `Smtp__Host`, `Smtp__From` | Relay host and one bare sender address |
| `Smtp__Security`, `Smtp__Port` | Mandatory `StartTls` on 587 by default, or `SslOnConnect` on 465. Override the port with 1–65535. Plaintext `Local` defaults to 1025 and only allows Mailpit or loopback without credentials. |
| `Smtp__User` | For authenticated TLS, set the user and exactly one of `Smtp__PasswordFile` or `Smtp__Password`. Omit all three for an unauthenticated relay. |
| `Smtp__PublicOrigin` | Trusted HTTPS origin with no credentials, path, query or fragment. Never derive it from a request. |
| `Smtp__TimeoutSeconds` | 1–15, default 10 for the whole SMTP attempt, capped by the delivery deadline |
| `Smtp__KeyDirectory` | Existing absolute path to the shared mail key ring. Mount read-only for workers and writable at `Email__KeyDirectory` for API replicas. Restrict filesystem access and encrypt the storage. Keep this ring separate from API authentication keys. |

Each worker submits one email at a time. Once the broker receipt is durable, SMTP can continue during a RabbitMQ outage.

| Email state | Meaning and action |
| --- | --- |
| `Queued` | Waiting for receipt or a safe retry. Temporary SMTP refusals and pre-submission network failures retry after 5, 10, 20 and 40 seconds plus jitter, within the expiry window. |
| `Sending` | One worker owns the attempt. An unfinished attempt becomes `Uncertain` after 60 seconds when a worker next polls. |
| `Accepted` | The relay accepted the message. Inbox delivery and account confirmation are separate. |
| `Uncertain` | The relay may have accepted the message. No automatic or operator replay. Stop any stalled sender and reconcile relay logs using the Message-ID, the delivery UUID without hyphens followed by `@` and the sender domain. |
| `Rejected`, `Exhausted`, `Unreadable` | Check the address or relay configuration, five-attempt limit, or matching key ring respectively. Fix the cause before selective replay. |
| `Expired` | The submission deadline passed. No replay. |
| `Superseded` | The delivery was no longer current when claimed. An already in-flight message can still arrive, but the API rejects the old link. |

Workers clear the encrypted payload on acceptance, uncertainty, detected supersession or expiry. Replayable failures retain it until expiry. Cleanup requires a running worker. Backups can contain older payloads.

## Dead letters

The broker delivery limit of eight applies to redeliveries of a single message. The outbox separately tracks up to eight publication attempts for the same delivery ID. A dead letter can coexist with a successful receipt.

Malformed, unsupported and unknown messages go to `accordry.dead.v1`. Restrict access and investigate the producer and message version. Never bulk-forward dead letters. Outbox rows and replay history have no automatic purge. Retain receipt identities across the redelivery and replay window.

## Inspect and recover

Check failures after worker interruptions, especially event 2014. A replacement worker recorded an uncertain SMTP outcome and will not retry it.

Run from the repository root with PostgreSQL running, the current migrator image built and migrations already applied. Check the Compose project and database target first. `--no-deps` skips startup of dependencies. These commands use migrator credentials and do not apply migrations.

```powershell
docker compose run --rm --no-deps migrator --delivery-failures
$delivery = Read-Host 'Delivery ID'
docker compose run --rm --no-deps migrator --delivery-status $delivery
```

The list returns up to 50 replayable failures and uncertain submissions, oldest first. Pass the last delivery ID after `--delivery-failures` for the next page. Queued and in-flight work is absent. A `Ready` delivery can still have failed SMTP. Check the separate `Email` line.

Only a current, unexpired, replayable failure has a failure ID. A replaced link can still show `Rejected` without a failure ID. Never replay an `Uncertain` submission. Resolve the cause and obtain approval for the specific delivery before running the next block in the same shell. Use a non-blank operator ID of at most 128 characters without control characters.

```powershell
$failure = Read-Host 'Failure ID'
$operatorId = Read-Host 'Operator ID'
docker compose run --rm --no-deps migrator --replay-delivery $delivery $failure $operatorId
```

Replay resets only the failed stage's attempt budget and appends an audit record atomically. It does not extend expiry or issue a new link. The operator ID is a supplied label. Restrict access to the migrator and retain the authenticated operator's execution log. Recheck status after an interrupted command. A stale failure ID cannot reset a later failure.

Stop workers before restoring a database. Keep the restored installation isolated from live queues and external delivery until pending work has been reconciled. A database snapshot can predate a successful receipt or SMTP submission.

## Diagnostics

Set `OTEL_EXPORTER_OTLP_ENDPOINT` on the worker process to an HTTPS collector base URL or loopback HTTP. Compose does not forward it or provide a collector. Compare `delivery.pending.age` (seconds) with `delivery.queue.depth`, `delivery.dead.depth`, `delivery.publications`, `delivery.receipts` and `delivery.reconnects`. Queue snapshots exclude unacknowledged deliveries. A disconnected worker cannot refresh broker measurements. Check worker logs and the broker before interpreting a flat graph as an empty queue.

`delivery.pending.age` measures the oldest unexpired delivery awaiting broker receipt. It excludes the SMTP backlog. Inspect `delivery.smtp` traces and `delivery.smtp.attempts` by outcome for submission. A crash can prevent telemetry export. Use `--delivery-status` to check the durable record.
