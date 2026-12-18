# Local PostgreSQL

Run from the repository root in PowerShell 7.4+ with Docker running Linux containers. Native development, EF tooling and .NET tests also need the exact SDK in [global.json](../../global.json).

## Full stack

```powershell
docker compose up -d --build
docker compose ps -a
```

Once `postgres` is healthy and `migrator` exits with code 0, both API replicas start. Only HAProxy publishes a port. [Readiness](http://127.0.0.1:8080/health/ready) can return 503 briefly before switching to `Healthy`. For persistent failures, run `docker compose logs --tail 50 postgres migrator api proxy` and check [probe behaviour](Api.md).

For concurrent checkouts set distinct `COMPOSE_PROJECT_NAME` and `ACCORDRY_PORT` values before starting. Keep the same project name for all commands. Run `docker compose down` before switching to native mode.

**Preserve `pgdata`, `api-password` and `migrator-password` together.** Normal shutdown retains them. Adding `--volumes` deletes them. If startup reports incomplete initialisation, check the project name and volumes first. An existing cluster needs its initialisation marker and both password files. Surviving credentials also block a fresh cluster. Recover a matching set before retrying.

## Native API

Use a fresh shell without `Database__*` overrides. The [native overlay](../../compose.native.yaml) makes the database network non-internal and publishes PostgreSQL on loopback. Set `ACCORDRY_DATABASE_PORT` before startup if 5432 is occupied.

```powershell
$stack = @('compose', '-f', 'compose.yaml', '-f', 'compose.native.yaml')
docker @stack up -d --build --wait postgres && docker @stack run --build --rm --no-deps migrator
```

After the migrator succeeds, use the same shell. The example reads the published port from Docker and keeps the API password out of command arguments and history.

```powershell
$binding = docker @stack port postgres 5432
if ($binding -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'Expected a loopback PostgreSQL port.' }
$port = $Matches[1]
try {
    $env:Database__Password = docker @stack exec -T postgres cat /tmp/accordry-api/password
    if ($LASTEXITCODE -ne 0 -or !$env:Database__Password) { throw 'Missing API password.' }
    dotnet run --project backend/src/Accordry.Api -e DOTNET_ENVIRONMENT=Development `
        -e Database__Host=127.0.0.1 -e Database__Port=$port -e Database__SslMode=Disable `
        -- --urls http://127.0.0.1:5080
}
finally {
    $env:Database__Password = $null
}
```

Check [readiness](http://127.0.0.1:5080/health/ready) and [OpenAPI](http://127.0.0.1:5080/openapi/v1.json). Stop the API with Ctrl+C, then run `docker @stack down` before returning to the full stack.

## Connection settings

API environment variables override appsettings. The migrator reads environment variables only. Each process requires `Database__Host` and exactly one of `Database__Password` or `Database__PasswordFile`. Compose mounts each role's password read-only at `/run/credentials/password`.

| Variable | Default | Constraints and overrides |
| --- | --- | --- |
| `Database__Name` | `accordry` | Provisioned on first boot |
| `Database__Port` | 5432 | 1–65535. The native overlay changes only the host port. |
| `Database__SslMode` | `VerifyFull` | The only alternative is `Disable`, used locally. |
| `Database__PoolSize` | 10 | 1–100 per process. Compose sets 2 for the migrator. |
| `Database__ConnectTimeoutSeconds` | 3 | 1–60. The migrator also caps this at 20 seconds and the job limit. |
| `Database__CommandTimeoutSeconds` | 15 | 1–600. Compose sets 60 for the migrator. |
| `MigrationTimeoutSeconds` | 120 | 1–1800 for the whole migration job |

## Schema changes

`accordry_migrator` owns the database and the `accordry` schema. The migrator rejects a different schema owner. The API runs as `accordry_api`. Add and test explicit runtime grants when introducing tables.

EF compares the model with its snapshot through the [design-time factory](../src/Accordry.Migrator/DesignTimeFactory.cs) without connecting to PostgreSQL. Restore the solution first. Restoring the tool alone leaves the migrator without project assets on a fresh checkout.

```powershell
dotnet restore Accordry.slnx --locked-mode
dotnet tool restore
$projects = @('--project', 'backend/src/Accordry.Persistence', '--startup-project', 'backend/src/Accordry.Migrator')
dotnet ef migrations has-pending-model-changes @projects
```

For an intentional model change, keep mappings in snake_case and preserve compatibility with older replicas.

1. Run `dotnet ef migrations add ChangeName @projects` with a descriptive name in place of `ChangeName`.
2. In the new migration's main `.cs` file, change `public partial class` to `internal sealed partial class` as in the [baseline](../src/Accordry.Persistence/Migrations/20261218151852_Baseline.cs). The timestamped public name triggers CA1707. Save with LF line endings on Windows.
3. Review `Up`, `Down` and the snapshot. Repeat the model check, then rebuild and rerun the local migrator. Correct migrations already applied to shared databases with a new migration.

## Verification

```powershell
dotnet test --project backend/tests/Accordry.Persistence.IntegrationTests
pwsh -NoProfile -File scripts/Test-Containers.ps1 -Scan
```

The persistence suite uses Testcontainers and restores committed data and migration history into a separate database in the same cluster. The Compose script exercises database recovery, replica replacement and shutdown, scans four images with Trivy and removes its own test stack. Neither command needs a running development stack.
