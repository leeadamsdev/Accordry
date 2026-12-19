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
| [Mailpit inbox](Messaging.md#account-email), local testing only | `http://127.0.0.1:8025` | `ACCORDRY_MAILPIT_PORT` |

[Registration](Api.md#email-verification) and [password recovery](Api.md#password-recovery) are independently disabled by default. For a local round trip, use a synthetic address, enable both in the same shell and verify the account before requesting a reset.

```powershell
$env:ACCORDRY_REGISTRATION_ENABLED = 'true'
$env:ACCORDRY_PASSWORD_RECOVERY_ENABLED = 'true'
docker compose up -d
```

Set either variable to `'false'` and repeat `docker compose up -d`. Compose recreates the API replicas. A restart alone keeps their old settings. These switches do not stop the worker or cancel queued mail.

For a random API port (`ACCORDRY_PORT=0`), set `ACCORDRY_PUBLIC_ORIGIN` to a valid HTTPS origin before startup. The worker rejects port zero. Use a fixed port for links that must point back to this stack.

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

For persistent 503s, inspect `docker compose logs --tail 50 postgres redis migrator api proxy`. Check port bindings and the TLS volume if the proxy exited. If `/api/v1/auth/csrf` returns 403 after replacing the proxy, run `docker compose restart api` to refresh its trusted address. For other 403s check [CSRF and feature switches](Api.md#browser-authentication).

Run `docker compose down` before switching modes. **Adding `--volumes` deletes the database, keys and credentials.**

## Volumes and recovery

For a database restore, stop the worker and API traffic. Restore into an isolated project with matching credentials and key protection certificate. Start with **empty Redis** so sessions from the other database cannot be reused. Run the migrator, start fresh replicas and verify readiness and sign-in before routing traffic. A live process can still hold cached keys. Keep the worker stopped until you reconcile restored [delivery state](Messaging.md) with the broker.

- **PostgreSQL** requires matching `pgdata`, `api-password`, `migrator-password` and `worker-password` volumes. Existing clusters without the `.accordry-worker` marker get a worker login via a private socket before TCP startup. Once marked, a missing worker password blocks startup. Recover the matching volumes if provisioning was interrupted. Check the project name before attempting recovery.
- **Data Protection** stores encrypted keys in PostgreSQL. Back up the matching `protection` volume separately. The local migrator creates a three-year RSA certificate only when both the PFX and stored keys are absent. Recover the original PFX if keys already exist. Replacing it alone leaves the keys unreadable.
- **HAProxy** uses a separate one-year localhost certificate. To renew, stop the stack with `docker compose down`, remove only this project's `proxy-tls` volume, restart and recreate pinned clients.
- **Redis** shares its internal network and `redis-password` volume only with API replicas. A restart preserves the password but signs everyone out and resets rate limits. Its 128 MiB limit rejects writes that require more memory. A successful readiness ping does not guarantee write capacity.
- **RabbitMQ** keeps node state and both credentials in `rabbitmq-data`. Each boot imports [permissions](../../infrastructure/rabbitmq/start.sh) and copies only the worker password into `rabbitmq-password`. The API has no broker network or credentials. The bootstrap user `accordry` has no resource grants.
- **Email** uses an independent `mail-keys` volume for queued recipients and link tokens. Protect these keys separately from database backups and restore the matching keys before resuming submissions. Mailpit has no persistent inbox volume.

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

The worker requires [SMTP and mail keys](Messaging.md#account-email) even when both API switches are off. Set `RabbitMQ__Host` and exactly one of `RabbitMQ__Password` or `RabbitMQ__PasswordFile`. Compose mounts the latter read-only at `/run/rabbitmq/password`. Outside Compose, provision `accordry_worker` as a PostgreSQL login before migration and as a separate RabbitMQ user in the `accordry` virtual host. Use distinct credentials and match the [broker permissions](../../infrastructure/rabbitmq/start.sh). The default exchange can route to every queue in the virtual host.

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
| `Auth__PasswordRecoveryEnabled` | `false` | Compose reads `ACCORDRY_PASSWORD_RECOVERY_ENABLED`. Enables both recovery endpoints independently of registration. |
| `Auth__PasswordResetLifetimeSeconds` | 1800 | 60–3600. Compose reads `ACCORDRY_PASSWORD_RESET_LIFETIME_SECONDS`. Affects newly issued links only. |
| `Email__KeyDirectory` | Unset | Required when registration or recovery is enabled. Absolute, existing shared directory. API replicas need write access. Mount the same keys read-only for workers at `Smtp__KeyDirectory`. |
| `Auth__IdleSeconds` / `Auth__LifetimeSeconds` | 1800 / 43200 | 1 ≤ idle ≤ lifetime ≤ 604800. Use identical values on all replicas. |

Set `DataProtection__CertificatePath` on the migrator and every replica to the same restricted, passwordless PFX with a current RSA private key of at least 2048 bits. Only the local Compose migrator uses `DataProtection__LocalCertificatePath` instead to allow generation. Supplying both settings to the migrator fails startup.

## Schema changes

1. Apply migrations through `PasswordRecovery` before upgrading APIs or workers. The migrator serialises upgrades, checks schema ownership, applies [runtime grants](../src/Accordry.Migrator/Migrations/RuntimePrivileges.cs) and initialises the [key ring](../src/Accordry.Migrator/DataProtection/KeyRingBootstrap.cs). A key check can fail after schema changes commit. Recover the matching certificate and rerun the migrator.
2. Upgrade **all workers** before enabling password recovery. Older workers treat recovery mail as superseded and erase its payload. New workers can process existing verification mail. If upgrading from receipt-only workers, keep registration disabled until the upgrade is complete.
3. Deploy all API replicas with matching settings. Check write permissions, both key rings and delivery with a synthetic account before opening traffic. Readiness can pass without the audit table or write access.
4. For rollback, disable recovery everywhere and keep compatible workers until outstanding deliveries are reconciled. Retain the expanded schema and mail keys. Disabling registration still allows [verification](Api.md#email-verification).

### Runtime access and audit

- `accordry_api` reads, inserts and updates accounts, reads and inserts protected keys and can only insert audit and outbox rows. It has no grants on claims, logins, tokens or migration history.
- The API can read, insert and delete pending verifications and resets. Each table holds one row at most per account. Consumption, replacement or account deletion removes the row. Expiry alone does not. `accordry_worker` reads only delivery IDs from these tables. It reads the outbox and updates delivery state and encrypted payloads, with no access to accounts or authentication keys.
- Registration and reset commit their account, link, audit and email changes together. Reset rotates the security stamp. If Redis cleanup fails, the old sessions remain unusable until expiry.
- Login and explicit revocation write an `authorised` event before creating or removing the Redis session. This records the decision even if the session change fails or the target is missing. Rate limits and session renewal run independently. Failed login events omit the account ID.
- `accordry.authentication_events` stores an event ID, UTC instant, action, outcome and optional account ID. Events survive account deletion and are included in backups. Set retention and operator access before production. There is no automatic purge.

Forgot-password targets at least 250 ms for accepted lookups. All lookups require the reset table. Slow transactions can still reveal timing differences, and write-only failures can affect eligible addresses alone.

### EF tooling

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

Testcontainers covers populated upgrades, concurrent migrations, role permissions, dump/restore, verification and password recovery. Two API processes and two workers exercise competing redemptions, session revocation and Mailpit delivery. The Compose script checks opt-in settings, then runs a disposable stack with registration and recovery disabled. It verifies HTTPS routing, authentication failures, isolation and recovery before removing its containers, project images, volumes and networks.

`-Scan` runs Trivy on all eight images. It reports high and critical findings and fails on those with an available fix, unsupported operating systems or missing inventory. Review unfixed findings even when the command succeeds. Omit `-Scan` for a smoke test.

### Redis scripts

Rebuild the API after editing the [authentication scripts](../src/Accordry.Api/Authentication/Scripts). Only top-level `.lua` files are embedded. [RedisScriptTests](../tests/Accordry.Persistence.IntegrationTests/Authentication/RedisScriptTests.cs) checks compilation with `SCRIPT LOAD`. The authentication tests exercise the scripts across replicas.

For editor diagnostics, open the repository root with Lua Language Server. [Lua 5.1 settings](../../.luarc.json) and [Redis definitions](../src/Accordry.Api/Authentication/Scripts/Types/Redis.lua) are editor-only. When adding a Redis command, check both the definitions and the [Compose ACL](../../infrastructure/redis/start.sh). The test container uses a different user.
