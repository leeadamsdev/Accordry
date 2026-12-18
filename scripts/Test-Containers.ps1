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

function Get-ReplicaAddress([string[]] $Ids) {
    # HAProxy observes the frontend address of each dual-homed API.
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
        if ($networks.Count -ne 1 -or $networks[0] -ne "${project}_default" -or
            ($Container.Mounts | Where-Object Type -eq 'volume')) {
            throw 'The proxy must only join the frontend network and have no database volumes.'
        }
    }
    elseif ($Service -in 'api', 'migrator') {
        $mounts = @($Container.Mounts | Where-Object Type -ne 'tmpfs')
        if ($mounts.Count -ne 1 -or $mounts[0].Name -ne "${project}_$Service-password" -or
            $mounts[0].Destination -ne '/run/credentials' -or $mounts[0].RW) {
            throw "Expected only the private read-only $Service credential volume."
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
        if ($bindings.Count -ne 1 -or $bindings[0].HostIp -ne '127.0.0.1') {
            throw 'Expected a single loopback proxy binding.'
        }
    }
    elseif ($container.HostConfig.PublishAllPorts -or $container.HostConfig.PortBindings.PSObject.Properties.Name) {
        throw "A port on $Service was published directly."
    }

    Assert-DatabaseIsolation $container $Service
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

function Get-Status([string] $Path) {
    try {
        $options = @{
            SkipHttpErrorCheck = $true
            NoProxy = $true
            DisableKeepAlive = $true
            MaximumRedirection = 0
            ConnectionTimeoutSeconds = 2
            OperationTimeoutSeconds = 2
        }
        $response = Invoke-WebRequest "http://$endpoint$Path" @options
        if ($Path -eq '/unmapped' -and $response.StatusCode -eq 404) {
            # Invoke-WebRequest can return application/problem+json as bytes.
            $problem = [Text.Encoding]::UTF8.GetString($response.RawContentStream.ToArray()) | ConvertFrom-Json
            if ($response.Headers['Content-Type'][0] -notlike 'application/problem+json*' -or
                $problem.status -ne 404 -or $problem.code -cne 'not_found' -or
                $problem.traceId -cnotmatch '^[0-9a-f]{32}$' -or $problem.traceId -cne $response.Headers['X-Trace-Id'][0]) {
                throw 'Expected a correlated Problem Details response through HAProxy.'
            }
        }
        return $response.StatusCode
    }
    catch [System.Net.Http.HttpRequestException], [System.Threading.Tasks.TaskCanceledException], [System.TimeoutException] {
        # Startup and deliberate interruptions may temporarily prevent a response.
        return 0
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
    $started = docker inspect --format '{{.Id}} {{.State.StartedAt}}' @Ids $proxy $migrator
    docker stop $Database | Out-Null
    Wait-Unavailable

    # Recreate the database container to prove the cluster survives outside its writable layer.
    docker @compose up -d --no-deps --no-build --force-recreate --wait --wait-timeout 45 postgres
    $restored = docker @compose ps -q postgres
    if (!$restored -or $restored -eq $Database -or (Get-ClusterIdentifier $restored) -ne $cluster) {
        throw 'Expected a new PostgreSQL container with the original cluster.'
    }

    Wait-Routing $Ids
    $after = docker inspect --format '{{.Id}} {{.State.StartedAt}}' @Ids $proxy $migrator
    if (Compare-Object $started $after) {
        throw 'The database recovery restarted the API, proxy or migrator.'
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

$failure = $null
$originalPort = $env:ACCORDRY_PORT
try {
    # Docker allocates the host port atomically, even for concurrent test runs.
    $env:ACCORDRY_PORT = '0'
    $native = docker @compose --file (Join-Path $PSScriptRoot '../compose.native.yaml') config --format json | ConvertFrom-Json
    $ports = @($native.services.postgres.ports)
    if ($ports.Count -ne 1 -or $ports[0].host_ip -ne '127.0.0.1' -or $ports[0].target -ne 5432) {
        throw 'Expected a single loopback PostgreSQL binding for native development.'
    }

    docker @compose build
    docker @compose run --rm --no-deps -T proxy haproxy -c -f /usr/local/etc/haproxy/haproxy.cfg
    docker @compose up -d --no-build

    $proxy = docker @compose ps -q proxy
    $ids = @(docker @compose ps -q api)
    $postgres = docker @compose ps -q postgres
    $migrator = docker @compose ps -a -q migrator
    if (!$proxy -or !$postgres -or !$migrator -or $ids.Count -ne 2 -or $ids[0] -eq $ids[1]) {
        throw 'Expected PostgreSQL, a migration job, a proxy and two distinct API replicas.'
    }
    Assert-ContainerSettings $postgres 'postgres'
    Assert-RecoveryGuard $postgres
    Assert-ContainerSettings $migrator 'migrator'
    Assert-ContainerSettings $proxy 'proxy'
    foreach ($id in $ids) {
        Assert-ContainerSettings $id 'api'
    }
    $endpoint = docker @compose port proxy 8080
    if ($endpoint -notmatch '^127\.0\.0\.1:[1-9]\d*$') {
        throw 'Expected an assigned loopback port.'
    }

    # Scan the immutable image IDs while exercising the running containers.
    $scanJob = $null
    if ($Scan) {
        $apiImage, $proxyImage, $migratorImage, $postgresImage = docker inspect --format '{{.Image}}' $ids[1] $proxy $migrator $postgres
        $scanScript = Join-Path $PSScriptRoot 'Test-ContainerImages.ps1'
        $scanJob = Start-ThreadJob {
            & $using:scanScript -ApiImage $using:apiImage -ProxyImage $using:proxyImage `
                -MigratorImage $using:migratorImage -PostgresImage $using:postgresImage
        }
    }

    try {
        Wait-Routing $ids
        Test-DatabaseRecovery $postgres $ids
        Test-Recovery $ids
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
        docker @compose logs --tail 30 proxy migrator
    }
    catch {
        Write-Warning "Failed to retrieve diagnostics for $project."
    }
    throw $failure
}
finally {
    try {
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
    }
}
