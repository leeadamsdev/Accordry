# Accordry API

Start [Compose or the native API](Database.md). Routes under `/api/v1` currently exist only in the [HTTP test fixture](../tests/Accordry.Api.IntegrationTests/Http/HttpApiFixture.cs).

## Probe a running instance

| GET path | Direct API response |
| --- | --- |
| `/health/live` | 200 `Healthy` without a database query. |
| `/health/ready` | 200 `Healthy` while the host is running and PostgreSQL reports `accordry_migrator` as owner of the `accordry` schema. Otherwise 503 `Unhealthy`. |
| `/openapi/v1.json` | OpenAPI 3.1 in Development. The Compose APIs run in Production and return 404. |

Health responses are uncached plain text. The database check has a 650 ms timeout. A successful probe does not prove all migrations have run.

HAProxy checks readiness every two seconds. Two consecutive successes enable a replica and two failures remove it. With no ready replicas, even `/health/live` can return a proxy-generated 503.

## Review a contract change

From the repository root, use the SDK pinned in [global.json](../../global.json). Generation is opt-in and needs no database credentials or collector.

```powershell
dotnet build backend/src/Accordry.Api -c Release -p:OpenApiGenerateDocumentsOnBuild=true
git diff --no-index --ignore-cr-at-eol backend/contracts/accordry.json backend/src/Accordry.Api/obj/accordry.json
```

After a successful build, Git exits 0 for a match or 1 for a difference. CI fails on drift. Review changed paths, operation IDs, status codes and schemas. Update the [snapshot](../contracts/accordry.json) only for intentional changes.

```powershell
Copy-Item backend/src/Accordry.Api/obj/accordry.json backend/contracts/accordry.json
```

Run the API suite without Docker. It compares the live Development document with the snapshot and checks that Production hides the document.

```powershell
dotnet test --project backend/tests/Accordry.Api.IntegrationTests -c Release
```

## Add an endpoint

- Group Minimal API routes by feature under `/api/v1`. Name each operation and declare response types and statuses. Plan a migration and overlap period for breaking changes.
- Use explicit request types with validation attributes, camelCase properties and string enums. JSON binding is case-sensitive and rejects unknown or duplicate properties, quoted numbers for numeric fields and integer enum values. Maximum depth is 32 including the root.
- Use opaque string IDs, UTC instants ending in `Z`, `YYYY-MM-DD` dates and decimal strings with a currency code for money. Define omitted versus null fields for updates. Bound cursor pages and use a unique ordering tie-breaker.

Kestrel allows 1 MiB per body and 10 seconds for headers. `Http__RequestTimeoutSeconds` defaults to 20 and accepts 1–25, below HAProxy's 30-second server timeout. Pass cancellation through I/O. A timeout or disconnect does not establish whether a write committed.

## Handle failures

Check the content type before parsing. Proxy and transport errors may lack a body. RFC 9457 responses use `application/problem+json` with `type`, `title`, `status`, `code` and `traceId`. Branch on status and code. Validation adds `errors` keyed by camelCase field name with an array of messages per field.

| Status | Code |
| --- | --- |
| 400 | `invalid_request` for binding, `validation_failed` for field validation |
| 401 / 403 | `unauthorised` / `forbidden` |
| 404 / 405 / 409 | `not_found` / `method_not_allowed` / `conflict` |
| 413 / 415 / 429 | `payload_too_large` / `unsupported_media_type` / `rate_limit_exceeded` |
| 500 | `internal_error` |
| 503 | `dependency_timeout` for a thrown `TimeoutException`, `service_unavailable` for an empty 503 |
| 504 | `request_timeout` |
| Other 4xx / 5xx | `request_rejected` / `internal_error` |

## Trace a request

Match `X-Trace-Id` or `traceId` to `TraceId` in the API's JSON console logs. Incoming W3C trace IDs are caller-controlled. Logs record the method, route template or `unmatched`, status, duration, version and instance. GET probes skip request logging, tracing and duration metrics.

For OTLP HTTP/protobuf export, set `OTEL_EXPORTER_OTLP_ENDPOINT` on the API process to an HTTPS base URL or loopback HTTP URL. Credentials, queries and fragments in the URL fail startup. The exporter appends `v1/traces` and `v1/metrics`. Unset it to disable export. Compose does not forward this variable or `Http__RequestTimeoutSeconds` from the host by default.
