# Backend infrastructure

Run from the repository root in PowerShell 7.4+ with Docker Compose and Linux containers. Native development, EF tooling and tests require the [pinned SDK](../../global.json).

For parallel checkouts, choose a unique `COMPOSE_PROJECT_NAME` and free host ports before startup. Keep the same project name through shutdown. Use separate browser profiles for stacks on the same hostname because cookies are shared across ports.

## Full stack

```powershell
docker compose up -d --build
docker compose ps -a
```

Expect healthy PostgreSQL, Redis, RabbitMQ and Mailpit, `migrator` exited with code 0, two API replicas and a worker. Check `docker compose logs --tail 30 worker` for `Delivery worker ready`. HAProxy publishes two loopback listeners.

| Listener | Default | Port override |
| --- | --- | --- |
| API, with TLS terminated at HAProxy | `https://127.0.0.1:8443` | `ACCORDRY_PORT` |
| [Mailpit inbox](Messaging.md#verification-email), local testing only | `http://127.0.0.1:8025` | `ACCORDRY_MAILPIT_PORT` |

Registration is off by default. To exercise [email verification](Api.md#email-verification) locally, use a synthetic address and run the following in the same shell. Compose recreates the API replicas when the setting changes.

```powershell
$env:ACCORDRY_REGISTRATION_ENABLED = 'true'
docker compose up -d
```

Set the variable to `'false'` and repeat `docker compose up -d` to disable registration. A restart alone does not apply environment changes. If Docker allocates a random API port (`ACCORDRY_PORT=0`), set `ACCORDRY_PUBLIC_ORIGIN` to a valid HTTPS origin before startup. The worker rejects port zero.

[Readiness](Api.md#diagnose-a-running-instance) can return 503 until HAProxy admits a replica. This check trusts the project's certificate for one client only.

```powershell
. ./scripts/Test-Proxy.ps1
$client = New-ProxyClient (docker compose ps -q proxy) (docker compose port proxy 8443)
try {
    $client.GetStringAsync('/health/ready').GetAwaiter().GetResult()
}
finally {
    $client.Dispose()
}
```

For persistent 503s, inspect `docker compose logs --tail 50 postgres redis migrator api proxy`. Check port bindings and the TLS volume if the proxy exited. If `/api/v1/auth/csrf` returns 403 after replacing the proxy, restart the API replicas to refresh the trusted proxy address. For other 403s check [CSRF and registration](Api.md#browser-authentication).

Run `docker compose down` before switching modes. **Adding `--volumes` deletes the database, keys and credentials.**

## Volumes and recovery

For a database restore, stop the worker and API traffic. Restore into an isolated project with matching credentials and key protection certificate. Start with **empty Redis** so sessions from the other database cannot be reused. Run the migrator, start fresh replicas and verify readiness and sign-in before routing traffic. A live process can still hold cached keys. Keep the worker stopped until you reconcile restored [delivery state](Messaging.md) with the broker.

- **PostgreSQL** requires matching `pgdata`, `api-password`, `migrator-password` and `worker-password` volumes. Existing clusters without the `.accordry-worker` marker get a worker login via a private socket before TCP startup. Once marked, a missing worker password blocks startup. Recover the matching volumes if provisioning was interrupted. Check the project name before attempting recovery.
- **Data Protection** stores encrypted keys in PostgreSQL. Back up the matching `protection` volume separately. The local migrator creates a three-year RSA certificate only when both the PFX and stored keys are absent. Recover the original PFX if keys already exist. Replacing it alone leaves the keys unreadable.
- **HAProxy** uses a separate one-year localhost certificate. To renew, stop the stack with `docker compose down`, remove only this project's `proxy-tls` volume, restart and recreate pinned clients.
- **Redis** shares its internal network and `redis-password` volume only with API replicas. A restart preserves the password but signs everyone out and resets rate limits. Its 128 MiB limit rejects writes that require more memory. A successful readiness ping does not guarantee write capacity.
- **RabbitMQ** keeps node state and both credentials in `rabbitmq-data`. Each boot imports [permissions](../../infrastructure/rabbitmq/start.sh) and copies only the worker password into `rabbitmq-password`. The API has no broker network or credentials. The bootstrap user `accordry` has no resource grants.
- **Email** uses an independent `mail-keys` volume for queued recipients and verification tokens. Treat these files as secrets. Protect backups separately from the database and restore the matching keys before resuming submissions. Mailpit has no persistent inbox volume.

## Native API

Use a fresh shell without API overrides. This mode starts PostgreSQL, Redis and the migrator only. Use full Compose for email delivery. The [overlay](../../compose.native.yaml) publishes PostgreSQL and Redis on loopback and makes their networks non-internal. Override ports 5432 and 6379 with `ACCORDRY_DATABASE_PORT` and `ACCORDRY_REDIS_PORT`. The API uses port 5080 and needs an existing trusted ASP.NET Core development certificate. The [certificate check](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-dev-certs) leaves system trust unchanged.

```powershell
dotnet dev-certs https --check --trust
if ($LASTEXITCODE -ne 0) { throw 'Use the full stack with its pinned certificate instead.' }
$stack = @('compose', '-f', 'compose.yaml', '-f', 'compose.native.yaml')
docker @stack up -d --build --wait postgres redis && docker @stack up --build --no-deps --exit-code-from migrator migrator
if ($LASTEXITCODE -ne 0) { throw 'Check the dependency and migrator logs before starting the API.' }
```

Continue in the same shell. Keep the stopped migrator until the PFX has been copied. The block removes temporary secrets on exit. If the shell is killed, remove the printed directory's three files and then the directory.

```powershell
dotnet build backend/src/Accordry.Api
if ($LASTEXITCODE -ne 0) { throw 'API build failed.' }
$binding = docker @stack port postgres 5432
if ($binding -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'Expected a loopback PostgreSQL port.' }
$port = $Matches[1]
$binding = docker @stack port redis 6379
if ($binding -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'Expected a loopback Redis port.' }
$redisPort = $Matches[1]
$directory = [IO.Directory]::CreateTempSubdirectory()
Write-Host "Temporary API credentials directory $($directory.FullName)"
$path = Join-Path $directory.FullName 'keys.pfx'
$dbFile = Join-Path $directory.FullName 'database'
$redisFile = Join-Path $directory.FullName 'redis'
try {
    docker @stack cp migrator:/app/protection/keys.pfx "$path"
    if ($LASTEXITCODE -ne 0) { throw 'Could not copy the key protection certificate.' }
    docker @stack cp postgres:/tmp/accordry-api/password "$dbFile"
    if ($LASTEXITCODE -ne 0) { throw 'Could not copy the database credential.' }
    docker @stack cp redis:/run/credentials/password "$redisFile"
    if ($LASTEXITCODE -ne 0) { throw 'Could not copy the Redis credential.' }
    dotnet run --no-build --project backend/src/Accordry.Api -e DOTNET_ENVIRONMENT=Development `
        -e Database__Host=127.0.0.1 -e Database__Port=$port -e Database__SslMode=Disable `
        -e Redis__Host=127.0.0.1 -e Redis__Port=$redisPort -e Redis__Ssl=false `
        -e "Database__PasswordFile=$dbFile" -e "Redis__PasswordFile=$redisFile" `
        -e "DataProtection__CertificatePath=$path" -- --urls https://localhost:5080
}
finally {
    foreach ($file in $path, $dbFile, $redisFile) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
    }
    $directory.Delete()
}
```

Check [readiness](https://localhost:5080/health/ready) and [OpenAPI](https://localhost:5080/openapi/v1.json). This HTTPS listener bypasses HAProxy. Stop with Ctrl+C, then run `docker @stack down` before returning to full Compose.

## Process configuration

API command-line arguments override environment variables, which override [appsettings.json](../src/Accordry.Api/appsettings.json). The migrator reads only environment variables. Compose only forwards settings defined in [compose.yaml](../../compose.yaml). All three .NET processes require `Database__Host` and exactly one of `Database__Password` or `Database__PasswordFile`. Compose mounts each role's password read-only at `/run/credentials/password`.

The worker requires [SMTP and mail keys](Messaging.md#verification-email) even when registration is disabled. Set `RabbitMQ__Host` and exactly one of `RabbitMQ__Password` or `RabbitMQ__PasswordFile`. Compose mounts the latter read-only at `/run/rabbitmq/password`. Outside Compose, provision `accordry_worker` as a PostgreSQL login before migration and as a separate RabbitMQ user in the `accordry` virtual host. Use distinct credentials and match the [broker permissions](../../infrastructure/rabbitmq/start.sh). The default exchange can route to every queue in the virtual host.

The API requires `Redis__Host` and exactly one of `Redis__Password` or `Redis__PasswordFile`. Compose mounts the latter read-only at `/run/redis/password`. For external Redis, match the [ACL](../../infrastructure/redis/start.sh) before upgrading the API. Sessions use [HSETEX](https://redis.io/docs/latest/commands/hsetex/) for per-browser expiry and require Redis 8 or later. A successful PING alone cannot verify these permissions.

| Variable | Default | Limits and Compose overrides |
| --- | --- | --- |
| `Database__Name` | `accordry` | Provisioned on first boot |
| `Database__Port` | 5432 | 1–65535. The native overlay changes only the published port. |
| `Database__SslMode` | `VerifyFull` | The only other accepted value is `Disable`, used for local Compose and the native example. |
| `Database__PoolSize` | 10 | 1–100 per process. Compose migrator uses 2. |
| `Database__ConnectTimeoutSeconds` | 3 | 1–60. Worker caps at 10, migrator at 20 and the configured job timeout. |
| `Database__CommandTimeoutSeconds` | 15 | 1–600. Compose migrator uses 60. |
| `MigrationTimeoutSeconds` | 120 | 1–1800. Applies to migrations and delivery inspection or replay commands. |
| `Redis__User` | `accordry` | Restricted to session and rate-limit keys |
| `Redis__Port` | 6379 | 1–65535 |
| `Redis__Ssl` | `true` | Local Compose and the native example use `false`. |
| `Redis__TimeoutMilliseconds` | 2000 | 100–10000 for connection and asynchronous operations |
| `RabbitMQ__Tls` | `true` | Local Compose uses `false` on the private broker network. |
| `RabbitMQ__Port` | 5671 with TLS, 5672 without | 1–65535 |
| `RabbitMQ__TimeoutSeconds` | 5 | 1–10 |
| `RabbitMQ__PollMilliseconds` | 1000 | 100–10000 between idle publisher polls. The SMTP loop polls independently every second. |
| `Http__TrustedProxy` | Unset | Compose resolves `proxy` at startup. Restart API replicas if its address changes. |
| `Auth__RegistrationEnabled` | `false` | Compose reads `ACCORDRY_REGISTRATION_ENABLED`. Enables registration and resend. |
| `Auth__VerificationLifetimeSeconds` | 86400 | 60–86400. Affects newly issued links only. |
| `Email__KeyDirectory` | Unset | Required when registration is enabled. Absolute, existing shared directory. API replicas need write access. Mount the same keys read-only for workers at `Smtp__KeyDirectory`. |
| `Auth__IdleSeconds` / `Auth__LifetimeSeconds` | 1800 / 43200 | 1 ≤ idle ≤ lifetime ≤ 604800. Use identical values on all replicas. |

Set `DataProtection__CertificatePath` on the migrator and every replica to the same restricted, passwordless PFX with a current RSA private key of at least 2048 bits. Only the local Compose migrator uses `DataProtection__LocalCertificatePath` instead to allow generation. Supplying both settings to the migrator fails startup.

## Schema changes

Use the migrator for upgrades. It serialises migrations, checks that `accordry_migrator` owns the `accordry` schema, applies [runtime grants](../src/Accordry.Migrator/Migrations/RuntimePrivileges.cs) and initialises the [key ring](../src/Accordry.Migrator/DataProtection/KeyRingBootstrap.cs). A failed key check can follow committed schema changes. Recover the certificate and rerun the migrator.

`accordry_api` can read, insert and update accounts, read and insert protected keys and only insert authentication events and outbox records. It has no grants on claims, logins, tokens or migration history. `accordry_worker` can read the outbox and update delivery state. It cannot read accounts or keys.

Apply migrations through `PendingEmailVerification` before starting the worker. The API may read, insert and remove pending records. Workers can read only their delivery IDs. Each unconfirmed account has at most one pending record. A resend replaces it, verification or account deletion removes it, and otherwise expired metadata remains until replaced.

Keep registration off until all APIs and workers have been upgraded. Old clients must move password selection to [verification](Api.md#email-verification). For rollback, disable registration, stop workers and retain the expanded schema, mail keys and queued messages. A receipt-only worker cannot schedule SMTP.

API readiness can pass without the audit table. Account creation and its audit event commit together. Login and explicit session revocation require a successful audit write before the session change. An `authorised` event records the decision even if Redis subsequently fails or the target session is missing. Rate limits and session renewal run independently.

`accordry.authentication_events` stores the event ID, UTC instant, action, outcome and an optional account ID. Failed logins omit the account ID. The migrator owns the table. Events survive account removal and are included in database backups. There is no automatic purge. Set retention and operator access before production.

Check model drift without a running database through the [design-time factory](../src/Accordry.Migrator/Migrations/DesignTimeFactory.cs).

```powershell
dotnet restore Accordry.slnx --locked-mode
dotnet tool restore
$projects = @('--project', 'backend/src/Accordry.Persistence', '--startup-project', 'backend/src/Accordry.Migrator')
dotnet ef migrations has-pending-model-changes @projects
```

For an intentional model change, keep the same shell open.

1. Run `dotnet ef migrations add ChangeName @projects` with a descriptive name.
2. In the main migration file, match the [baseline](../src/Accordry.Persistence/Migrations/20261218151852_Baseline.cs) declaration (`internal sealed partial class`) to avoid CA1707. Save generated files with LF endings.
3. Review `Up`, `Down` and the snapshot for data loss and compatibility with older replicas. Repeat the drift check and rebuild the stack. Correct migrations already applied to shared databases with a new migration.

## Verification

Run the [fast API suite](Api.md#review-an-api-change) without Docker. For both suites, use `dotnet test --solution Accordry.slnx -c Release -- --minimum-expected-tests 1`. The minimum applies per discovered module.

Run just the persistence suite or the separate Compose checks with Docker running.

```powershell
dotnet test --project backend/tests/Accordry.Persistence.IntegrationTests -c Release
pwsh -NoProfile -File scripts/Test-Containers.ps1 -Scan
```

Testcontainers covers populated upgrades, concurrent migrations, role permissions, dump/restore and email verification with two API processes and two workers. The Compose script uses a disposable project with registration disabled. It checks HTTPS routing, authentication failures, service isolation and recovery, then removes its containers, project images, volumes and networks.

`-Scan` runs Trivy on all eight images. It reports high and critical findings and fails on those with an available fix, unsupported operating systems or missing inventory. Review unfixed findings even when the command succeeds. Omit `-Scan` for a smoke test.

### Redis scripts

Rebuild the API after editing the [authentication scripts](../src/Accordry.Api/Authentication/Scripts). Only top-level `.lua` files are embedded. [RedisScriptTests](../tests/Accordry.Persistence.IntegrationTests/Authentication/RedisScriptTests.cs) checks compilation with `SCRIPT LOAD`. The authentication tests exercise the scripts across replicas.

For editor diagnostics, open the repository root with Lua Language Server. [Lua 5.1 settings](../../.luarc.json) and [Redis definitions](../src/Accordry.Api/Authentication/Scripts/Types/Redis.lua) are editor-only. When adding a Redis command, check both the definitions and the [Compose ACL](../../infrastructure/redis/start.sh). The test container uses a different user.
