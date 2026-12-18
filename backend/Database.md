# Local PostgreSQL

Run these commands from the repository root. Docker Compose uses the project name to isolate the database, network and credential volumes. Set `COMPOSE_PROJECT_NAME` and `ACCORDRY_PORT` when running multiple checkouts.

```powershell
docker compose up --build
```

PostgreSQL creates the local roles on first boot. The migrator must finish successfully before either API starts. HAProxy serves [readiness](http://127.0.0.1:8080/health/ready) when a replica can reach the expected schema. Check `docker compose ps -a` and `docker compose logs postgres migrator` if startup fails.

Use `docker compose down` to stop. Keep the data and both password volumes together. Removing volumes destroys local data or credentials. Startup refuses to initialise a new cluster when either password file already exists. If initialisation was interrupted, investigate before retrying. Preserve existing volumes and recover a matching set from backup if necessary.

## Native development

Use the optional overlay in a separate PowerShell session. It publishes PostgreSQL on loopback only. Set `ACCORDRY_DATABASE_PORT` to choose a different host port. Stop any existing stack for this project before switching network configurations.

```powershell
$stack = @('compose', '-f', 'compose.yaml', '-f', 'compose.native.yaml')
docker @stack up -d --build --wait postgres
docker @stack run --build --rm --no-deps migrator
```

After a successful migration, start the native API. Use a fresh shell with no pre-existing database settings. The password stays out of the command line and shell history.

```powershell
$env:Database__Host = '127.0.0.1'
$env:Database__Port = $env:ACCORDRY_DATABASE_PORT ?? '5432'
$env:Database__SslMode = 'Disable'
try {
    $env:Database__Password = docker @stack exec -T postgres cat /tmp/accordry-api/password
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the runtime credential.' }
    dotnet run --project backend/src/Accordry.Api -- --urls http://127.0.0.1:5080
}
finally {
    $env:Database__Password = $null
}
```

Stop with `docker @stack down`. Access to Docker grants access to the local credentials.

## Configuration and schema changes

The API uses ASP.NET Core configuration. Environment variables override appsettings. The migrator uses environment variables only. Set `Database__Host` and one of `Database__PasswordFile` or `Database__Password` for each process. The defaults are database `accordry`, port 5432 and `Database__SslMode=VerifyFull`. The isolated Compose stack and loopback example explicitly disable TLS for local development.

The bootstrap administrator provisions the database. The migrator connects as `accordry_migrator`, the database and schema owner. The API connects as `accordry_api`. Its initial access covers connecting and inspecting schema metadata. Add and test specific grants when the first application tables are introduced.

`Database__PoolSize` defaults to 10 per process. Compose reserves a maximum of two connections for the migrator. Budget for all replicas, rolling updates and administrative access. `Database__ConnectTimeoutSeconds` and `Database__CommandTimeoutSeconds` default to 3 and 15. Compose allows 60 seconds per migration command. `MigrationTimeoutSeconds` limits the whole migration run to 120 seconds by default. The migrator caps its connection timeout at the shorter of 20 seconds and the job limit, leaving time to exit within Compose’s 30-second stop grace period.

```powershell
dotnet tool restore
$projects = @('--project', 'backend/src/Accordry.Persistence', '--startup-project', 'backend/src/Accordry.Migrator')
dotnet ef migrations add ChangeName @projects
dotnet ef migrations has-pending-model-changes @projects
```

Use explicit lower-case snake_case mappings in the `accordry` schema. Review generated operations before running the migrator. Apply additive changes first and keep earlier replicas compatible. The migrator rejects a pre-existing `accordry` schema owned by another role before applying migrations. For a failed run, inspect the failure and migration history, correct the cause and repeat the migrator. Use a corrective migration for changes already applied to shared databases.

## Verification

```powershell
dotnet test --project backend/tests/Accordry.Api.IntegrationTests
dotnet test --project backend/tests/Accordry.Persistence.IntegrationTests
pwsh -NoProfile -File scripts/Test-Containers.ps1 -Scan
```

The first suite runs without Docker. The second uses disposable PostgreSQL instances and verifies a custom-format backup restored into a separate database with the same roles, including API readiness against the restored copy. The last command exercises the full stack with its own volumes, checks database and replica recovery, and scans all four images. These tests do not constitute a production backup policy.
