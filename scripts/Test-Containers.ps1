#Requires -Version 7.4
<#
.SYNOPSIS
    Build and exercise a disposable, two-replica Compose project.
.EXAMPLE
    pwsh -NoProfile -File scripts/Test-Containers.ps1 -Scan
#>
[CmdletBinding()]
param([switch] $Scan)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$project = "accordry-test-$([guid]::NewGuid().ToString('N'))"
$compose = @('compose', '--file', (Join-Path $PSScriptRoot '../compose.yaml'), '--project-name', $project)

. (Join-Path $PSScriptRoot 'Test-Proxy.ps1')

function Get-ReplicaAddress([string[]] $Ids) {
    # HAProxy observes only the frontend address of each API.
    docker inspect @Ids | ConvertFrom-Json | ForEach-Object {
        $address = $_.NetworkSettings.Networks."${project}_default".IPAddress
        if (!$address) { throw "Missing proxy network address for $($_.Id)." }
        $address
    }
}

function Assert-DatabaseIsolation($Container, [string] $Service) {
    if ($Service -eq 'postgres') {
        $networks = @($Container.NetworkSettings.Networks.PSObject.Properties.Name)
        $database = "${project}_database"
        if ($networks.Count -ne 1 -or $networks[0] -ne $database -or
            (docker network inspect --format '{{.Internal}}' $database) -ne 'true') {
            throw 'PostgreSQL must only join the private database network.'
        }
    }
    elseif ($Service -eq 'proxy') {
        $networks = @($Container.NetworkSettings.Networks.PSObject.Properties.Name)
        $volumes = @($Container.Mounts | Where-Object Type -eq 'volume')
        if ((Compare-Object @("${project}_default", "${project}_mailpit") $networks) -or
            $volumes.Count -ne 1 -or $volumes[0].Name -ne "${project}_proxy-tls") {
            throw 'Expected an isolated proxy with only its own TLS volume.'
        }
    }
    elseif ($Service -eq 'worker') {
        $networks = @($Container.NetworkSettings.Networks.PSObject.Properties.Name)
        $mounts = @($Container.Mounts | Where-Object Type -ne 'tmpfs')
        $database = $mounts | Where-Object Destination -eq '/run/credentials'
        $broker = $mounts | Where-Object Destination -eq '/run/rabbitmq'
        if ((Compare-Object @("${project}_database", "${project}_rabbitmq", "${project}_mailpit") $networks) -or
            $mounts.Count -ne 3 -or $database.Name -ne "${project}_worker-password" -or $database.RW -or
            $broker.Name -ne "${project}_rabbitmq-password" -or $broker.RW) {
            throw 'Unexpected worker networks or credential mounts.'
        }
    }
    elseif ($Service -in 'api', 'migrator') {
        $mounts = @($Container.Mounts | Where-Object Type -ne 'tmpfs')
        $password = @($mounts | Where-Object Destination -eq '/run/credentials')
        $protection = @($mounts | Where-Object Destination -eq '/app/protection')
        $expected = 2
        if ($Service -eq 'api') {
            $expected = 4
            $redis = @($mounts | Where-Object Destination -eq '/run/redis')
            if ($redis.Count -ne 1 -or $redis[0].Name -ne "${project}_redis-password" -or $redis[0].RW) {
                throw 'Expected a read-only Redis credential mount on the API.'
            }
        }
        if ($mounts.Count -ne $expected -or $password.Count -ne 1 -or $password[0].Name -ne "${project}_$Service-password" -or
            $password[0].RW -or $protection.Count -ne 1 -or $protection[0].Name -ne "${project}_protection" -or
            $protection[0].RW -ne ($Service -eq 'migrator')) {
            throw "Unexpected $Service credential or key protection mounts."
        }
    }
}

function Assert-ContainerSettings([string] $Id, [string] $Service) {
    $container = (docker inspect $Id | ConvertFrom-Json)[0]
    $labels = $container.Config.Labels
    if ($labels.'com.docker.compose.project' -ne $project -or $labels.'com.docker.compose.service' -ne $Service) {
        throw "Unexpected container ownership for $Id."
    }

    if ($Service -eq 'migrator') {
        if ($container.State.Status -ne 'exited' -or $container.State.ExitCode -ne 0) {
            throw 'The migration job did not exit successfully.'
        }
    }
    elseif (!$container.State.Running) {
        throw "Expected $Service to be running."
    }

    if ($Service -eq 'proxy') {
        $bindings = @($container.NetworkSettings.Ports.PSObject.Properties | ForEach-Object Value | Where-Object { $_ })
        if ($bindings.Count -ne 2 -or ($bindings.HostIp -ne '127.0.0.1')) {
            throw 'Expected loopback bindings for the API and Mailpit inbox only.'
        }
    }
    elseif ($container.HostConfig.PublishAllPorts -or $container.HostConfig.PortBindings.PSObject.Properties.Name) {
        throw "A port on $Service was published directly."
    }

    Assert-DatabaseIsolation $container $Service
    if ($Service -in 'api', 'worker') {
        $keys = @($container.Mounts | Where-Object Destination -eq '/app/mail-keys')
        if ($keys.Count -ne 1 -or $keys[0].Name -ne "${project}_mail-keys" -or $keys[0].RW -ne ($Service -eq 'api')) {
            throw "Unexpected mail key mount for $Service."
        }
    }
    $user = switch ($Service) {
        'postgres' { '^postgres$' }
        'proxy' { '^haproxy$' }
        default { '^[1-9][0-9]*$' }
    }
    if ($container.Config.User -notmatch $user -or !$container.HostConfig.ReadonlyRootfs) {
        throw "Expected non-root user and read-only root for $Id."
    }
    if ('ALL' -notin $container.HostConfig.CapDrop -or 'no-new-privileges:true' -notin $container.HostConfig.SecurityOpt) {
        throw "Missing container privilege restrictions for $Id."
    }
}

function Get-RoutedAddresses {
    docker @compose logs --no-color --no-log-prefix proxy | ForEach-Object {
        if ($_ -match 'backend=api server=\S+ address=(\S+) status=404 ') {
            $Matches[1]
        }
    }
}

function Wait-Routing([string[]] $Ids) {
    $addresses = @(Get-ReplicaAddress $Ids)
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        # Only count this batch's ordinary requests. Probes and old replicas must not satisfy it.
        $offset = @(Get-RoutedAddresses).Count
        $healthy = (Get-Status '/health/ready') -eq 200
        for ($i = 0; $healthy -and $i -lt 6; $i++) {
            $healthy = (Get-Status '/unmapped') -eq 404
        }
        if ($healthy) {
            $batch = @(Get-RoutedAddresses | Select-Object -Skip $offset)
            $observed = @($batch | Sort-Object -Unique)
            if ($batch.Count -eq 6 -and !(Compare-Object $addresses $observed)) {
                Write-Host "Verified routing to $addresses"
                return
            }
        }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Traffic did not converge on $addresses."
}

function Wait-Unavailable {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        if ((Get-Status '/health/ready') -eq 503 -and (Get-Status '/unmapped') -eq 503) { return }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Expected HTTP 503 for readiness and ordinary traffic with no ready replicas.'
}

function Get-ClusterIdentifier([string] $Id) {
    $control = docker exec --user postgres --env LC_ALL=C $Id pg_controldata
    $identifier = $control | Select-String '^Database system identifier:\s+(\d+)$'
    if (!$identifier) { throw 'Cannot identify the PostgreSQL cluster.' }
    return $identifier.Matches[0].Groups[1].Value
}

function Assert-RecoveryGuard([string] $Database) {
    # Point only this invocation at an absent cluster. --version keeps a missed guard non-mutating.
    $PSNativeCommandUseErrorActionPreference = $false
    $output = docker exec --env PGDATA=/missing-cluster $Database start-accordry --version 2>&1
    if ($LASTEXITCODE -ne 1 -or "$output" -notmatch 'Recover the matching database and credential volumes') {
        throw 'Expected startup to reject existing credentials without the original cluster.'
    }
}

function Test-DatabaseRecovery([string] $Database, [string[]] $Ids) {
    $cluster = Get-ClusterIdentifier $Database
    $started = docker inspect --format '{{.Id}} {{.State.StartedAt}}' @Ids $proxy $migrator $worker
    docker stop $Database | Out-Null
    Wait-Unavailable

    # Recreate the database container to prove the cluster survives outside its writable layer.
    docker @compose up -d --no-deps --no-build --force-recreate --wait --wait-timeout 45 postgres
    $restored = docker @compose ps -q postgres
    if (!$restored -or $restored -eq $Database -or (Get-ClusterIdentifier $restored) -ne $cluster) {
        throw 'Expected a new PostgreSQL container with the original cluster.'
    }

    Wait-Routing $Ids
    $after = docker inspect --format '{{.Id}} {{.State.StartedAt}}' @Ids $proxy $migrator $worker
    if (Compare-Object $started $after) {
        throw 'The database recovery restarted the API, proxy, migrator or worker.'
    }
    Write-Host 'Verified database persistence and routing recovery without restarting the application.'
}

function Test-Recovery([string[]] $Ids) {
    $victim, $survivor = $Ids
    docker kill $victim | Out-Null
    Wait-Routing @($survivor)

    docker rm --volumes $victim | Out-Null
    docker @compose up -d --no-build --no-recreate --no-deps api
    $replacement = @(docker @compose ps -q api)
    if ($replacement.Count -ne 2 -or $victim -in $replacement -or $survivor -notin $replacement) {
        throw 'Expected the survivor and a new API container.'
    }
    Wait-Routing $replacement

    docker @compose stop api
    foreach ($id in $replacement) {
        if ((docker inspect --format '{{.State.ExitCode}}' $id) -ne '0') {
            throw "Container $id did not exit cleanly."
        }
    }
    Wait-Unavailable
    docker start @replacement | Out-Null
    Wait-Routing $replacement
}

function Test-RedisRecovery([string[]] $Ids) {
    $started = docker inspect --format '{{.Id}} {{.State.StartedAt}}' @Ids
    docker @compose stop redis
    Wait-Unavailable
    docker @compose start redis
    Wait-Routing $Ids
    Test-ProxyAuthentication
    $after = docker inspect --format '{{.Id}} {{.State.StartedAt}}' @Ids
    if (Compare-Object $started $after) {
        throw 'Redis recovery restarted an API replica.'
    }
    Write-Host 'Verified Redis reconnection without restarting the API.'
}

$failure = $null
$originalPort = $env:ACCORDRY_PORT
$originalInboxPort = $env:ACCORDRY_MAILPIT_PORT
$originalOrigin = $env:ACCORDRY_PUBLIC_ORIGIN
$originalRegistration = $env:ACCORDRY_REGISTRATION_ENABLED
$originalRecovery = $env:ACCORDRY_PASSWORD_RECOVERY_ENABLED
$originalResetLifetime = $env:ACCORDRY_PASSWORD_RESET_LIFETIME_SECONDS
try {
    # Docker allocates the host port atomically, even for concurrent test runs.
    $env:ACCORDRY_PORT = '0'
    $env:ACCORDRY_MAILPIT_PORT = '0'
    $env:ACCORDRY_PUBLIC_ORIGIN = 'https://127.0.0.1:8443'
    # Check the opt-in mappings without enabling account mail in the running stack.
    $env:ACCORDRY_REGISTRATION_ENABLED = 'true'
    $env:ACCORDRY_PASSWORD_RECOVERY_ENABLED = 'true'
    $env:ACCORDRY_PASSWORD_RESET_LIFETIME_SECONDS = '900'
    $native = docker @compose --file (Join-Path $PSScriptRoot '../compose.native.yaml') config --format json | ConvertFrom-Json
    $settings = $native.services.api.environment
    if ($settings.Auth__RegistrationEnabled -ne 'true' -or $settings.Auth__PasswordRecoveryEnabled -ne 'true' -or
        $settings.Auth__PasswordResetLifetimeSeconds -ne '900') {
        throw 'Compose must forward registration, recovery and reset lifetime overrides to the API.'
    }
    $ports = @($native.services.postgres.ports)
    if ($ports.Count -ne 1 -or $ports[0].host_ip -ne '127.0.0.1' -or $ports[0].target -ne 5432) {
        throw 'Expected a single loopback PostgreSQL binding for native development.'
    }
    $ports = @($native.services.redis.ports)
    if ($ports.Count -ne 1 -or $ports[0].host_ip -ne '127.0.0.1' -or $ports[0].target -ne 6379) {
        throw 'Expected a single loopback Redis binding for native development.'
    }

    $env:ACCORDRY_REGISTRATION_ENABLED = 'false'
    $env:ACCORDRY_PASSWORD_RECOVERY_ENABLED = 'false'
    $env:ACCORDRY_PASSWORD_RESET_LIFETIME_SECONDS = '1800'
    docker @compose build
    docker @compose run --rm --no-deps -T proxy haproxy -c -f /usr/local/etc/haproxy/haproxy.cfg
    docker @compose up -d --no-build

    $proxy = docker @compose ps -q proxy
    $ids = @(docker @compose ps -q api)
    $postgres = docker @compose ps -q postgres
    $migrator = docker @compose ps -a -q migrator
    $worker = docker @compose ps -q worker
    $mailpit = docker @compose ps -q mailpit
    if (!$proxy -or !$postgres -or !$migrator -or !$worker -or !$mailpit -or $ids.Count -ne 2 -or $ids[0] -eq $ids[1]) {
        throw 'Expected PostgreSQL, a migration job, a worker, Mailpit, a proxy and two distinct API replicas.'
    }
    Assert-ContainerSettings $worker 'worker'
    Assert-ContainerSettings $mailpit 'mailpit'
    Assert-ContainerSettings $postgres 'postgres'
    Assert-RecoveryGuard $postgres
    Assert-ContainerSettings $migrator 'migrator'
    Assert-ContainerSettings $proxy 'proxy'
    foreach ($id in $ids) {
        Assert-ContainerSettings $id 'api'
    }
    $endpoint = docker @compose port proxy 8443
    if ($endpoint -notmatch '^127\.0\.0\.1:[1-9]\d*$') {
        throw 'Expected an assigned loopback port.'
    }

    $proxyClient = New-ProxyClient $proxy $endpoint

    # Scan the immutable image IDs while exercising the running containers.
    $scanJob = $null
    if ($Scan) {
        $apiImage, $proxyImage, $migratorImage, $postgresImage = docker inspect --format '{{.Image}}' $ids[1] $proxy $migrator $postgres
        $redisImage, $rabbitImage, $workerImage = docker inspect --format '{{.Image}}' @(docker @compose ps -q redis) @(docker @compose ps -q rabbitmq) $worker
        $mailpitImage = docker inspect --format '{{.Image}}' $mailpit
        $scanScript = Join-Path $PSScriptRoot 'Test-ContainerImages.ps1'
        $scanJob = Start-ThreadJob {
            & $using:scanScript -ApiImage $using:apiImage -ProxyImage $using:proxyImage `
                -MigratorImage $using:migratorImage -PostgresImage $using:postgresImage `
                -RedisImage $using:redisImage -RabbitImage $using:rabbitImage -WorkerImage $using:workerImage `
                -MailpitImage $using:mailpitImage
        }
    }

    try {
        Wait-Routing $ids
        if ((Get-Status '/api/v1/messages') -ne 404) { throw 'Inbox must be absent from the API listener.' }
        Test-ProxyAuthentication
        Test-RedisRecovery $ids
        Test-DatabaseRecovery $postgres $ids
        Test-Recovery $ids
        & (Join-Path $PSScriptRoot 'Test-Messaging.ps1') -ProjectName $project -CheckApi {
            param([string[]] $Replicas)
            Wait-Routing $Replicas
        }
        docker @compose stop worker
        if ((docker inspect --format '{{.State.ExitCode}}' $worker) -ne '0') {
            throw 'The worker did not shut down cleanly.'
        }
        if ((docker @compose ps -q proxy) -ne $proxy) {
            throw 'The proxy was replaced during the recovery test.'
        }
    }
    finally {
        if ($scanJob) {
            try {
                $scanJob | Wait-Job | Receive-Job
                if ($scanJob.State -ne 'Completed') {
                    throw "Image scan ended in state $($scanJob.State)."
                }
            }
            finally {
                Remove-Job -Job $scanJob -Force
            }
        }
    }
}
catch {
    $failure = $_
    try {
        docker @compose ps -a
        docker @compose logs --tail 30 proxy migrator worker
    }
    catch {
        Write-Warning "Failed to retrieve diagnostics for $project."
    }
    throw $failure
}
finally {
    try {
        if ($proxyClient) { $proxyClient.Dispose() }
        # Only this run's randomly named project owns these resources.
        docker @compose down --remove-orphans --volumes --rmi local
        $projectFilter = "label=com.docker.compose.project=$project"
        $remaining = @(
            docker container ls -aq --filter $projectFilter
            docker network ls -q --filter $projectFilter
            docker volume ls -q --filter $projectFilter
            docker image ls -q --filter "reference=$project-*"
        )
        if ($remaining) {
            throw "Docker resources remain for $project ($remaining)."
        }
    }
    catch {
        if (!$failure) { throw }
        Write-Warning "Could not clean up $project. $($_.Exception.Message)"
    }
    finally {
        $env:ACCORDRY_PORT = $originalPort
        $env:ACCORDRY_MAILPIT_PORT = $originalInboxPort
        $env:ACCORDRY_PUBLIC_ORIGIN = $originalOrigin
        $env:ACCORDRY_REGISTRATION_ENABLED = $originalRegistration
        $env:ACCORDRY_PASSWORD_RECOVERY_ENABLED = $originalRecovery
        $env:ACCORDRY_PASSWORD_RESET_LIFETIME_SECONDS = $originalResetLifetime
    }
}
