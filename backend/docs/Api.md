# Accordry API

[Start Compose or the native API](Infrastructure.md). See the [OpenAPI contract](../contracts/accordry.json) for request and response schemas.

## Browser authentication

Use one HTTPS origin and cookie jar for all requests under `/api/v1/auth`.

1. Call `GET /csrf`. Keep the `__Host-Accordry-CSRF` cookie and send the JSON `token` in `X-CSRF-Token` on every POST and DELETE, including login and registration.
2. Send `application/json` with exactly the fields below. Keep the session cookie returned by login.
3. Fetch a new token after signing in, switching accounts or signing out. A change in another tab can invalidate the old token. Check `GET /me` before retrying a write.

Protected routes return 401 for a missing or expired session before checking CSRF. An invalid or missing CSRF token returns 403. Registration and resend also return 403 when registration is disabled.

| Method and path | Behaviour |
| --- | --- |
| `GET /csrf` | 200 with a request token |
| `POST /register` | Submit `email` only. Returns 202 for new and existing addresses. Only a new account queues a verification email. |
| `POST /resend-verification` | Submit `email` only. Returns 202 whether or not an eligible account exists. A new link replaces the previous one. |
| `POST /verify-email` | Submit `token` and a new `password`. Returns 204 once, without signing in. Invalid, superseded, expired and consumed links return 400. |
| `POST /login` | Submit `email` and `password`. Returns 200 with `id` and `email`, replacing any current browser session. Invalid credentials, unconfirmed email, lockout, disablement and accounts requiring a second factor all return 401. |
| `GET /me` | 200 with the current account's `id` and `email` |
| `GET /sessions` | 200 with up to ten sessions, newest first. Each has `id`, `current`, `createdAt`, `lastSeenAt` and `expiresAt`. |
| `DELETE /sessions/{id}` | 204 after revocation. Use the exact session ID from the list. Unknown, expired and other accounts' sessions return 404. Revoking the current session clears the cookie. |
| `DELETE /sessions` | 204 after revoking all sessions, including this browser |
| `POST /logout` | 204 after revoking this session and clearing the cookie |

### Email verification

[Enable registration](Infrastructure.md#full-stack) to test with Mailpit. The API commits the account, pending verification, audit event and encrypted delivery together. A 202 response does not guarantee delivery. Retrying registration never queues a second message.

Only the mailbox owner sets the password. Clients must move `password` from `/register` to `/verify-email`. A legacy unconfirmed account needs a resend. Verification replaces its old password. Confirmed accounts cannot reset passwords here.

1. Read `token` from the `/verify-email#token=…` fragment. Remove the fragment from browser history before loading third-party content. Never send the token in a request URL or log it.
2. Submit `{"token":"<link token>","password":"<chosen password>"}` to `/api/v1/auth/verify-email` with the **CSRF** token in `X-CSRF-Token`. Opening the link has no effect. The local stack has no frontend, so a browser GET to `/verify-email` returns 404.
3. After 204, sign in normally. If the response was lost, try signing in before requesting a new link. A second redemption cannot change the password. A password validation failure leaves the link usable.

Passwords require 15–128 Unicode code points and at least one non-whitespace character. Email matching ignores case and surrounding whitespace. Embedded whitespace and control characters are rejected. Verification checks the exact stored address, security stamp, current delivery ID, expiry and account status. Links default to 24 hours. Disabling registration stops new requests and resends but leaves issued links redeemable.

### Sessions

The `__Host-Accordry` cookie is Secure, HttpOnly and SameSite=Lax. Closing the browser leaves the server session active. The eleventh concurrent session evicts the oldest. Defaults are 30 minutes idle and 12 hours total. Polling `/me` or `/sessions` extends idle expiry up to the absolute deadline. Health and OpenAPI requests do not.

Revocation takes effect on the next request to either replica. Already authorised requests may finish. Each authenticated request checks the account and its Identity security stamp in PostgreSQL. Rotate that stamp when disabling an account to prevent dormant sessions becoming usable after re-enabling it.

### Throttling and outages

- Both replicas share a one-minute budget per client IP of 30 login attempts and 10 registration attempts. Registration also permits five attempts per normalised email per minute. Clients sharing a NAT address share the IP budget.
- Verification permits 30 submissions per IP per minute. Resend permits 10 requests per IP and one per normalised address per minute, including unknown addresses. A resend within 60 seconds of queueing a link returns 202 without replacing it **and still consumes the Redis allowance**. The database cooldown survives Redis restarts. A request over the Redis budget returns 429.
- Login reserves a slot per normalised email before checking the password. Success releases that slot. Five failed or pending checks trigger a 30-second delay, doubling on further failures up to eight minutes. Remaining attempts expire 15 minutes after the last reservation or release. Honour `Retry-After` in seconds on 429.
- A Redis outage blocks session validation and credential checks. A Redis restart clears sessions and throttling state. PostgreSQL outages block account checks and audit writes. A 503 or timeout during logout leaves revocation uncertain. Check `/me` after recovery and retry logout if still authenticated.

## Diagnose a running instance

| GET path | Direct API response |
| --- | --- |
| `/health/live` | 200 `Healthy` without checking dependencies |
| `/health/ready` | 200 `Healthy` when the host is running, `accordry_migrator` owns the schema, the API can read accounts and a stored key, Data Protection can protect a value and Redis answers PING. Otherwise 503 `Unhealthy`. |
| `/openapi/v1.json` | OpenAPI 3.1 in Development. Production, including Compose, returns 404. |

Health responses are uncached plain text. Database and Redis checks run concurrently with separate 650 ms cancellation budgets. Readiness does not check migration history, write permissions, mail keys, RabbitMQ or SMTP. Data Protection caches decrypted keys, so verify restores with a fresh process.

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

The suite needs no Docker. It compares the live Development document with the snapshot and verifies that Production hides the document. Rebuild after replacing the snapshot so the tests receive the new copy. Run the [persistence suite](Infrastructure.md#verification) for authentication and session behaviour across two HTTPS processes.

## Endpoint conventions

- Group routes by feature under `/api/v1`. Name each operation and declare response types and status codes. Keep changes compatible with deployed clients.
- Use explicit request types with validation attributes. JSON property names are case-sensitive camelCase. Binding rejects unknown or duplicate properties, quoted numeric values for number fields and integer enum values. The root counts towards the depth limit of 32.
- Use string enums, opaque string IDs, UTC instants ending in `Z`, `YYYY-MM-DD` dates and decimal strings with a currency code for money. Define how an omitted field differs from `null`. Bound page sizes and include a unique ordering tie-breaker.

Kestrel limits bodies to 1 MiB and allows 10 seconds for headers. `Http__RequestTimeoutSeconds` defaults to 20 and accepts 1–25. HAProxy's server timeout is 30 seconds. Pass the request cancellation token through I/O. A timeout or disconnect leaves the outcome of a write uncertain.

## Handle failures

Check `Content-Type` first. Health checks, proxy failures and early transport errors can bypass [Problem Details](../src/Accordry.Api/Http/ApiProblemWriter.cs). For `application/problem+json`, branch on `status` and `code`. The response also includes `type`, `title` and `traceId`. Validation adds `errors` with an array of messages per camelCase field name.

| Status | Code |
| --- | --- |
| 400 | `invalid_request` for binding, `validation_failed` for field errors, `invalid_verification_token` for an unusable link |
| 401 / 403 | `unauthorised` / `forbidden` |
| 404 / 405 / 409 | `not_found` / `method_not_allowed` / `conflict` |
| 413 / 415 / 429 | `payload_too_large` / `unsupported_media_type` / `rate_limit_exceeded` |
| 503 | `dependency_timeout` for a thrown `TimeoutException`, `service_unavailable` for database, Redis or key protection failures and empty 503 responses |
| 504 | `request_timeout` |
| Other 4xx / 5xx | `request_rejected` / `internal_error` |

## Trace a request

Match `X-Trace-Id` or `traceId` to `TraceId` in JSON console logs. Use `InstanceId` to identify the replica. Incoming W3C trace IDs are caller-controlled. GET probes skip request completion logs, traces and duration metrics.

Set `OTEL_EXPORTER_OTLP_ENDPOINT` on the API process to an HTTPS or loopback HTTP base URL for OTLP HTTP/protobuf export. Credentials, queries or fragments fail startup. The API appends `v1/traces` and `v1/metrics`. Unset the variable to disable export. Compose does not pass through this setting or `Http__RequestTimeoutSeconds` from the host.
