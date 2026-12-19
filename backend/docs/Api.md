# Accordry API

[Start Compose or the native API](Infrastructure.md). See the [OpenAPI contract](../contracts/accordry.json) for request and response schemas.

## Browser authentication

Use one HTTPS origin and cookie jar for all requests under `/api/v1/auth`.

1. Call `GET /csrf`. Keep the `__Host-Accordry-CSRF` cookie and send the JSON `token` in `X-CSRF-Token` on every POST and DELETE, including login and registration.
2. For requests with a body, send `application/json` with the exact fields below. Keep the session cookie returned by login. Logout and session revocation need no body.
3. Fetch a new token after signing in, switching accounts or signing out. A change in another tab can invalidate the old token. Check `GET /me` before retrying a write.

A missing or expired session on a protected route returns 401 before CSRF validation. A missing or invalid CSRF token returns 403. Check the feature switches below before treating a 403 as a token problem.

| Method and path | Behaviour |
| --- | --- |
| `GET /csrf` | 200 with a request token |
| `POST /register` | Submit `email` only. Returns 202 for new and existing addresses. Only a new account queues a verification email. |
| `POST /resend-verification` | Submit `email` only. Returns 202 whether or not an eligible account exists. A new link replaces the previous one. |
| `POST /verify-email` | Submit `token` and a new `password`. Returns 204 once, without signing in. Invalid, superseded, expired and consumed links return 400. |
| `POST /forgot-password` | Submit `email`. Returns an empty 202 for eligible, unknown, unverified and disabled accounts. Only eligible accounts can receive a reset link. |
| `POST /reset-password` | Submit `token` and a new `password`. Returns 204 once, revokes existing sessions and queues a notification. Sign in separately. |
| `POST /login` | Submit `email` and `password`. Returns 200 with `id` and `email`, replacing any current browser session. Invalid credentials, unconfirmed email, lockout, disablement and accounts requiring a second factor all return 401. |
| `GET /me` | 200 with the current account's `id` and `email` |
| `GET /sessions` | 200 with up to ten sessions, newest first. Each has `id`, `current`, `createdAt`, `lastSeenAt` and `expiresAt`. |
| `DELETE /sessions/{id}` | 204 after revocation. Use the exact session ID from the list. Unknown, expired and other accounts' sessions return 404. Revoking the current session clears the cookie. |
| `DELETE /sessions` | 204 after revoking all sessions, including this browser |
| `POST /logout` | 204 after revoking this session and clearing the cookie |

### Email verification

[Enable registration](Infrastructure.md#full-stack) to register or resend. Disabling it returns 403 for both requests but leaves issued links redeemable. Registration accepts only `{"email":"owner@example.test"}`. The mailbox owner sets the password at verification, replacing any password on a legacy unconfirmed account.

A repeat registration never sends more mail. Use `/resend-verification` for an existing unconfirmed account. Verification links expire after 24 hours by default.

### Password recovery

[Enable recovery](Infrastructure.md#full-stack) on every replica. Registration may stay disabled. Submit `{"email":"owner@example.test"}` to `/forgot-password`. Only confirmed, enabled accounts qualify. Reset links expire after 30 minutes by default.

Disabling recovery returns 403 for both requests, including redemption. It neither cancels queued mail nor invalidates pending links. Re-enabling can make an unused, unexpired link usable again.

A successful reset revokes the target account's sessions on their next request. A different account signed in on this browser keeps its session. Reset does not lift a lockout or bypass a second factor.

### Redeem an email link

A 202 discloses neither eligibility nor delivery. Check [Mailpit](Messaging.md#account-email) locally. Only a newly queued replacement invalidates the previous link. Messages can arrive out of order.

1. Read `token` from the `/verify-email#token=…` or `/reset-password#token=…` fragment. Neither page exists in the local stack. Opening a link does nothing. Clear the fragment from browser history before loading third-party content. Keep tokens out of HTTP URLs, logs and telemetry.
2. POST `{"token":"<link token>","password":"<new password>"}` to the matching `/api/v1/auth/verify-email` or `/api/v1/auth/reset-password` endpoint. Send the separate CSRF token in `X-CSRF-Token`. Passwords require 15–128 Unicode code points including at least one non-whitespace character.
3. A password validation error leaves the link usable. Each link requires the correct purpose, current delivery ID, exact stored email, security stamp and eligible account. An expired, replaced or consumed link returns 400.
4. After 204 or a lost response, fetch a fresh CSRF token and try signing in with the new password before requesting another link. Repeating redemption cannot change the password twice.

### Sessions

The `__Host-Accordry` cookie is Secure, HttpOnly and SameSite=Lax. Closing the browser leaves the server session active. The eleventh concurrent session evicts the oldest. Defaults are 30 minutes idle and 12 hours total. Polling `/me` or `/sessions` extends idle expiry up to the absolute deadline. Health and OpenAPI requests do not.

Revocation takes effect on the next request to either replica. Already authorised requests may finish. Each authenticated request checks the account and its Identity security stamp in PostgreSQL. Rotate that stamp when disabling an account to prevent dormant sessions becoming usable after re-enabling it.

### Throttling and outages

Redis enforces separate fixed windows per operation across replicas. Clients behind one NAT share an IP budget. Email matching ignores case and surrounding whitespace. Embedded whitespace and control characters are rejected.

| Operation | Per IP per minute | Per normalised email |
| --- | ---: | --- |
| Register | 10 | 5 per minute |
| Resend verification, forgot password | 10 each | 1 per minute each, including unknown addresses |
| Verify email, reset password | 30 each | No email supplied |
| Login | 30 | Progressive delay |

- On 429, wait `Retry-After` seconds. PostgreSQL also prevents link replacement within 60 seconds of queueing, even after a Redis restart. A request inside that cooldown can return 202, consume the Redis allowance and leave the existing link unchanged.
- Login reserves a slot before checking the password. Success releases one slot. Five failed or pending checks trigger a 30-second delay, doubling on further failures up to eight minutes. Remaining attempts expire 15 minutes after the last reservation or release.
- Redis outages block session validation and credential checks. Restarting the Compose Redis clears sessions and rate limits. PostgreSQL outages block account checks and audit writes. After a 503 or timeout during logout, check `/me` once service resumes and retry logout if still authenticated.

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
| 400 | `invalid_request` for binding, `validation_failed` for field errors, `invalid_verification_token` or `invalid_password_reset_token` for an unusable link |
| 401 / 403 | `unauthorised` / `forbidden` |
| 404 / 405 / 409 | `not_found` / `method_not_allowed` / `conflict` |
| 413 / 415 / 429 | `payload_too_large` / `unsupported_media_type` / `rate_limit_exceeded` |
| 503 | `dependency_timeout` for a thrown `TimeoutException`, `service_unavailable` for database, Redis or key protection failures and empty 503 responses |
| 504 | `request_timeout` |
| Other 4xx / 5xx | `request_rejected` / `internal_error` |

## Trace a request

Match `X-Trace-Id` or `traceId` to `TraceId` in JSON console logs. Use `InstanceId` to identify the replica. Incoming W3C trace IDs are caller-controlled. GET probes skip request completion logs, traces and duration metrics.

Set `OTEL_EXPORTER_OTLP_ENDPOINT` on the API process to an HTTPS or loopback HTTP base URL for OTLP HTTP/protobuf export. Credentials, queries or fragments fail startup. The API appends `v1/traces` and `v1/metrics`. Unset the variable to disable export. Compose does not pass through this setting or `Http__RequestTimeoutSeconds` from the host.
