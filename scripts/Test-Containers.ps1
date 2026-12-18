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
    docker inspect --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' @Ids
}

function Assert-ContainerSettings([string] $Id, [bool] $Proxy) {
    $container = (docker inspect $Id | ConvertFrom-Json)[0]
    if (!$container.State.Running -or $container.Config.Labels.'com.docker.compose.project' -ne $project) {
        throw "Unexpected container state or ownership for $Id."
    }

    if ($container.Config.User -notmatch '^(haproxy|[1-9][0-9]*)$' -or !$container.HostConfig.ReadonlyRootfs) {
        throw "Expected non-root user and read-only root for $Id."
    }

    if ('ALL' -notin $container.HostConfig.CapDrop -or 'no-new-privileges:true' -notin $container.HostConfig.SecurityOpt) {
        throw "Missing container privilege restrictions for $Id."
    }

    $bindings = @($container.NetworkSettings.Ports.PSObject.Properties | ForEach-Object Value | Where-Object { $_ })
    if ($Proxy) {
        if ($bindings.Count -ne 1 -or $bindings[0].HostIp -ne '127.0.0.1') {
            throw 'Expected a single loopback proxy binding.'
        }
    }
    elseif ($bindings.Count) {
        throw 'API port published directly.'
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

function Test-Recovery([string[]] $Ids) {
    $victim, $survivor = $Ids
    docker kill $victim | Out-Null
    Wait-Routing @($survivor)

    docker rm --volumes $victim | Out-Null
    docker @compose up -d --no-build --no-recreate api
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
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ((Get-Status '/health/ready') -ne 503) {
        if ([DateTime]::UtcNow -ge $deadline) {
            throw 'Expected HTTP 503 with all API replicas down.'
        }
        Start-Sleep -Milliseconds 500
    }

    docker @compose start api
    Wait-Routing $replacement
}

$failure = $null
$originalPort = $env:ACCORDRY_PORT
try {
    # Docker allocates the host port atomically, even for concurrent test runs.
    $env:ACCORDRY_PORT = '0'
    docker @compose build
    docker @compose run --rm --no-deps -T proxy haproxy -c -f /usr/local/etc/haproxy/haproxy.cfg
    docker @compose up -d --no-build

    $proxy = docker @compose ps -q proxy
    $ids = @(docker @compose ps -q api)
    if (!$proxy -or $ids.Count -ne 2 -or $ids[0] -eq $ids[1]) {
        throw 'Expected one proxy and two distinct API replicas.'
    }
    Assert-ContainerSettings $proxy $true
    foreach ($id in $ids) {
        Assert-ContainerSettings $id $false
    }
    $endpoint = docker @compose port proxy 8080
    if ($endpoint -notmatch '^127\.0\.0\.1:[1-9]\d*$') {
        throw 'Expected an assigned loopback port.'
    }

    # Scan the immutable image IDs while exercising the running containers.
    $scanJob = $null
    if ($Scan) {
        $apiImage = docker inspect --format '{{.Image}}' $ids[1]
        $proxyImage = docker inspect --format '{{.Image}}' $proxy
        $scanScript = Join-Path $PSScriptRoot 'Test-ContainerImages.ps1'
        $scanJob = Start-ThreadJob {
            & $using:scanScript -ApiImage $using:apiImage -ProxyImage $using:proxyImage
        }
    }

    try {
        Wait-Routing $ids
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
        docker @compose logs --tail 30 proxy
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
