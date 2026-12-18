# Accordry API

[Start Compose or the native API](Infrastructure.md). The [published contract](../contracts/accordry.json) currently contains two health endpoints. Routes under `/api/v1` exist only in the [HTTP test fixture](../tests/Accordry.Api.IntegrationTests/Http/HttpApiFixture.cs).

## Diagnose a running instance

| GET path | Direct API response |
| --- | --- |
| `/health/live` | 200 `Healthy` without checking dependencies |
| `/health/ready` | 200 `Healthy` when the host is running, `accordry_migrator` owns the schema, the API can read accounts and a stored key, and Data Protection can protect a value. Otherwise 503 `Unhealthy`. |
| `/openapi/v1.json` | OpenAPI 3.1 in Development. Production, including Compose, returns 404. |

Health responses are uncached plain text. The database check has a 650 ms cancellation budget. Readiness does not check migration history, Redis or RabbitMQ. Data Protection caches decrypted keys, so verify restores with a fresh process.

HAProxy probes readiness every two seconds with a one-second check timeout. Two successes admit a replica and two failures remove it. With no ready replicas, even `/health/live` can return a proxy-generated 503. Use the native listener to check a process directly.

## Review an API change

From the repository root, use the SDK in [global.json](../../global.json). Build-time generation needs no database, certificate or collector.

```powershell
dotnet build backend/src/Accordry.Api -c Release -p:OpenApiGenerateDocumentsOnBuild=true
if ($LASTEXITCODE -ne 0) { throw 'Contract generation failed.' }
git diff --no-index --ignore-cr-at-eol backend/contracts/accordry.json backend/src/Accordry.Api/obj/accordry.json
```

Git returns 0 for a match and 1 for differences. CI rejects drift. Review paths, operation IDs, status codes, headers and schemas. Only after accepting an intentional change, run `Copy-Item backend/src/Accordry.Api/obj/accordry.json backend/contracts/accordry.json`.

```powershell
dotnet test --project backend/tests/Accordry.Api.IntegrationTests -c Release
```

The suite needs no Docker. It compares the live Development document with the snapshot and verifies that Production hides the document. Rebuild after replacing the snapshot so the tests receive the new copy.

## Endpoint conventions

- Group routes by feature under `/api/v1`. Name each operation and declare response types and status codes. Keep changes compatible with deployed clients.
- Use explicit request types with validation attributes. JSON property names are case-sensitive camelCase. Binding rejects unknown or duplicate properties, quoted numeric values for number fields and integer enum values. The root counts towards the depth limit of 32.
- Use string enums, opaque string IDs, UTC instants ending in `Z`, `YYYY-MM-DD` dates and decimal strings with a currency code for money. Define how an omitted field differs from `null`. Bound page sizes and include a unique ordering tie-breaker.

Kestrel limits bodies to 1 MiB and allows 10 seconds for headers. `Http__RequestTimeoutSeconds` defaults to 20 and accepts 1–25. HAProxy's server timeout is 30 seconds. Pass the request cancellation token through I/O. A timeout or disconnect leaves the outcome of a write uncertain.

## Handle failures

Check `Content-Type` first. Health checks, proxy failures and early transport errors can bypass [Problem Details](../src/Accordry.Api/Http/ApiProblemWriter.cs). For `application/problem+json`, branch on `status` and `code`. The response also includes `type`, `title` and `traceId`. Validation adds `errors` with an array of messages per camelCase field name.

| Status | Code |
| --- | --- |
| 400 | `invalid_request` for binding, `validation_failed` for field errors |
| 401 / 403 | `unauthorised` / `forbidden` |
| 404 / 405 / 409 | `not_found` / `method_not_allowed` / `conflict` |
| 413 / 415 / 429 | `payload_too_large` / `unsupported_media_type` / `rate_limit_exceeded` |
| 503 | `dependency_timeout` for a thrown `TimeoutException`, `service_unavailable` for an empty 503 |
| 504 | `request_timeout` |
| Other 4xx / 5xx | `request_rejected` / `internal_error` |

## Trace a request

Match `X-Trace-Id` or `traceId` to `TraceId` in JSON console logs. Use `InstanceId` to identify the replica. Incoming W3C trace IDs are caller-controlled. GET probes skip request completion logs, traces and duration metrics.

Set `OTEL_EXPORTER_OTLP_ENDPOINT` on the API process to an HTTPS or loopback HTTP base URL for OTLP HTTP/protobuf export. Credentials, queries or fragments fail startup. The API appends `v1/traces` and `v1/metrics`. Unset the variable to disable export. Compose does not pass through this setting or `Http__RequestTimeoutSeconds` from the host.
