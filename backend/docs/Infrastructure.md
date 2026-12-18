# Backend infrastructure

Run commands from the repository root in PowerShell 7.4+ with Docker Compose and Linux containers. Native development, EF tooling and .NET tests require the [pinned SDK](../../global.json). For parallel checkouts, set a unique `COMPOSE_PROJECT_NAME` and free host ports **before** starting. Keep that project name for all commands, including shutdown.

## Full stack

```powershell
docker compose up -d --build
docker compose ps -a
```

Expect a healthy PostgreSQL instance, `migrator` exited with code 0 and two running API replicas. Only HAProxy publishes a port, `https://127.0.0.1:8443` by default. Override it with `ACCORDRY_PORT`. TLS terminates at the proxy.

[Readiness](Api.md) can return 503 until HAProxy admits a replica. This check pins the project's public certificate for one client without changing system trust.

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

If 503 persists, check `docker compose logs --tail 50 postgres migrator api proxy`. If the proxy itself exited, check the port binding and TLS volume. Stop with `docker compose down` before switching modes. **Adding `--volumes` deletes the database, keys and credentials.**

## Volumes and recovery

- **PostgreSQL** requires matching `pgdata`, `api-password` and `migrator-password` volumes. Startup rejects a missing `.accordry-initialised` marker, missing passwords or surviving passwords alongside an empty cluster. Check the project name before attempting recovery.
- **Data Protection** stores encrypted keys in PostgreSQL. Back up the matching `protection` volume separately. The local migrator creates a three-year RSA certificate only when both the PFX and stored keys are absent. A missing or mismatched PFX with existing keys requires recovery of the original certificate. Restart replicas after a restore to clear cached keys. Plan rotation before expiry.
- **HAProxy** uses a separate one-year localhost certificate. To renew, stop the stack with `docker compose down`, remove only this project's `proxy-tls` volume, restart and recreate pinned clients.
- **Redis and RabbitMQ** each have an internal network. The API uses neither yet. Redis retains `redis-password` and loses all keys on restart. At its 128 MiB limit it rejects writes that require more memory. RabbitMQ keeps its credentials and node state together in `rabbitmq-data`. Its `accordry` user has no application queue grants.

## Native API

Use a fresh shell without `Database__*` or `DataProtection__*` overrides. The [overlay](../../compose.native.yaml) publishes PostgreSQL on loopback and makes its Docker network non-internal. Set `ACCORDRY_DATABASE_PORT` if 5432 is busy. Start only PostgreSQL and the migrator.

```powershell
$stack = @('compose', '-f', 'compose.yaml', '-f', 'compose.native.yaml')
docker @stack up -d --build --wait postgres && docker @stack up --build --no-deps --exit-code-from migrator migrator
```

Continue in the same shell after exit code 0. Keep the stopped migrator until the PFX has been copied. Use a private temporary directory and remove the copy manually if the shell is killed.

```powershell
dotnet build backend/src/Accordry.Api
if ($LASTEXITCODE -ne 0) { throw 'API build failed.' }
$binding = docker @stack port postgres 5432
if ($binding -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'Expected a loopback PostgreSQL port.' }
$port = $Matches[1]
$directory = [IO.Directory]::CreateTempSubdirectory()
$path = Join-Path $directory.FullName 'keys.pfx'
try {
    docker @stack cp migrator:/app/protection/keys.pfx "$path"
    if ($LASTEXITCODE -ne 0) { throw 'Could not copy the key protection certificate.' }
    $env:Database__Password = docker @stack exec -T postgres cat /tmp/accordry-api/password
    if ($LASTEXITCODE -ne 0 -or !$env:Database__Password) { throw 'Missing API password.' }
    dotnet run --no-build --project backend/src/Accordry.Api -e DOTNET_ENVIRONMENT=Development `
        -e Database__Host=127.0.0.1 -e Database__Port=$port -e Database__SslMode=Disable `
        -e "DataProtection__CertificatePath=$path" -- --urls http://127.0.0.1:5080
}
finally {
    $env:Database__Password = $null
    [IO.File]::Delete($path)
    $directory.Delete()
}
```

Check [readiness](http://127.0.0.1:5080/health/ready) and [OpenAPI](http://127.0.0.1:5080/openapi/v1.json). This listener uses HTTP and bypasses HAProxy. Stop with Ctrl+C, then run `docker @stack down` before returning to full Compose.

## Process configuration

Environment variables override the API's `appsettings.json`. The migrator reads only environment variables. Both processes require `Database__Host` and exactly one of `Database__Password` or `Database__PasswordFile`. Compose mounts each role's password read-only at `/run/credentials/password`.

| Variable | Default | Limits and Compose overrides |
| --- | --- | --- |
| `Database__Name` | `accordry` | Provisioned on first boot |
| `Database__Port` | 5432 | 1–65535. The native overlay changes only the published port. |
| `Database__SslMode` | `VerifyFull` | Local Compose and the native example use `Disable`. |
| `Database__PoolSize` | 10 | 1–100 per process. Compose migrator uses 2. |
| `Database__ConnectTimeoutSeconds` | 3 | 1–60. Migrator caps at 20 and the configured job timeout. |
| `Database__CommandTimeoutSeconds` | 15 | 1–600. Compose migrator uses 60. |
| `MigrationTimeoutSeconds` | 120 | 1–1800. Cancellation budget for the migration job. |

Set `DataProtection__CertificatePath` on the migrator and every replica to the same restricted, passwordless PFX with a current RSA private key of at least 2048 bits. Only the local Compose migrator uses `DataProtection__LocalCertificatePath` instead to allow generation. Supplying both settings to the migrator fails startup.

## Schema changes

Use the migrator for upgrades. It serialises migrations, checks that `accordry_migrator` owns the `accordry` schema, applies [runtime grants](../src/Accordry.Migrator/RuntimePrivileges.cs) and initialises the key ring. A failed key check can follow committed schema changes. Recover the certificate and rerun the migrator.

`accordry_api` can read, insert and update accounts. It can read and insert protected keys. It has no grants on claims, logins, tokens or migration history. Extend and test grants when a feature needs access.

Check model drift without a running database through the [design-time factory](../src/Accordry.Migrator/DesignTimeFactory.cs).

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

```powershell
dotnet test --project backend/tests/Accordry.Persistence.IntegrationTests -c Release
pwsh -NoProfile -File scripts/Test-Containers.ps1 -Scan
```

Testcontainers checks upgrades, concurrent migrations, role permissions, replica key sharing and a real dump/restore. The Compose script creates and removes an isolated stack, tests HTTPS routing, failure recovery and service isolation, and scans six images. Omit `-Scan` for a local smoke test without Trivy.
