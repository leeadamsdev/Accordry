#Requires -Version 7.4
<#
.SYNOPSIS
    Check isolation and authentication in an existing, disposable Compose test project.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^accordry-test-[0-9a-f]{32}$')]
    [string] $ProjectName
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$compose = @('compose', '--file', (Join-Path $PSScriptRoot '../compose.yaml'), '--project-name', $ProjectName)

function Get-HealthyContainer([string] $Service) {
    $ids = @(docker @compose ps -q $Service)
    if ($ids.Count -ne 1) { throw "Expected one running $Service in $ProjectName." }
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    do {
        $container = (docker inspect $ids[0] | ConvertFrom-Json)[0]
        $labels = $container.Config.Labels
        if ($labels.'com.docker.compose.project' -ne $ProjectName -or $labels.'com.docker.compose.service' -ne $Service) {
            throw "Unexpected container ownership for $Service."
        }
        if ($container.State.Health.Status -eq 'healthy') { return $container }
        if (!$container.State.Running) { break }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "$Service did not become healthy."
}

function Assert-Isolation($Container, [string] $Service, [string] $Volume, [string[]] $Clients = @()) {
    $networkName = "${ProjectName}_$Service"
    $networks = @($Container.NetworkSettings.Networks.PSObject.Properties.Name)
    $network = (docker network inspect $networkName | ConvertFrom-Json)[0]
    $members = @($network.Containers.PSObject.Properties.Name)
    $allowed = @($Container.Id) + $Clients
    if (!$network.Internal -or $networks.Count -ne 1 -or $networks[0] -ne $networkName -or
        (Compare-Object $allowed $members)) {
        throw "Unexpected membership or exposure of the $Service network."
    }

    $hostConfig = $Container.HostConfig
    if ($hostConfig.PublishAllPorts -or $hostConfig.PortBindings.PSObject.Properties.Name -or
        $Container.Config.User -ne $Service -or !$hostConfig.ReadonlyRootfs -or
        'ALL' -notin $hostConfig.CapDrop -or 'no-new-privileges:true' -notin $hostConfig.SecurityOpt) {
        throw "Unexpected port publication or container privileges for $Service."
    }

    $mounts = @($Container.Mounts | Where-Object Type -ne 'tmpfs')
    $owners = @(docker container ls -aq --no-trunc --filter "volume=${ProjectName}_$Volume")
    if ($mounts.Count -ne 1 -or $mounts[0].Name -ne "${ProjectName}_$Volume" -or
        !$mounts[0].RW -or (Compare-Object $allowed $owners)) {
        throw "Unexpected mounts of the $Service volume."
    }
}

function Test-RedisAccess([string] $Id) {
    $probe = @'
set -eu
test "$(stat -c '%g:%a' /run/credentials)" = 1000:710
test "$(stat -c '%g:%a' /run/credentials/password)" = 1000:640
redis-cli ping | grep -q '^NOAUTH '
REDISCLI_AUTH=invalid redis-cli --user accordry ping 2>/dev/null | grep -q '^NOAUTH '
REDISCLI_AUTH="$(cat /run/credentials/password)"
export REDISCLI_AUTH
redis-cli --user accordry ping | grep -qx PONG
redis-cli --user accordry config get save | grep -q '^NOPERM '
redis-cli --user accordry get outside-namespace | grep -q '^NOPERM '
redis-cli --user accordry eval 'return 1' 1 outside-namespace | grep -q '^NOPERM '
id=$(cat /proc/sys/kernel/random/uuid)
session="accordry:session:probe-$id"
redis-cli --user accordry eval 'return redis.call("HSETEX", KEYS[1], "PX", 60000, "FIELDS", 2, "probe", 1, "other", 2)' 1 "$session" | grep -qx 1
redis-cli --user accordry hget "$session" probe | grep -qx 1
redis-cli --user accordry hdel "$session" probe | grep -qx 1
redis-cli --user accordry --raw hgetall "$session" | grep -qx other
redis-cli --user accordry unlink "$session" | grep -qx 1
counter="accordry:limit:probe-$id"
redis-cli --user accordry set "$counter" smoke EX 60 NX | grep -qx OK
redis-cli --user accordry get "$counter" | grep -qx smoke
redis-cli --user accordry del "$counter" | grep -qx 1
'@
    docker exec $Id sh -c ($probe.Replace("`r", ''))
}

function Test-RabbitAccess([string] $Id) {
    # Use stdin to keep the service password out of process arguments and test output.
    $probe = @'
set -eu
rabbitmqctl -q authenticate_user accordry < /var/lib/rabbitmq/password | grep -qx Success
for user in "" guest accordry; do
    if rabbitmqctl -q authenticate_user "$user" "$user" >/dev/null 2>&1; then
        echo 'RabbitMQ accepted anonymous, guest or invalid credentials.' >&2
        exit 1
    else
        # EX_DATAERR indicates authentication refusal, not a command or connection error.
        test "$?" -eq 65
    fi
done
'@
    docker exec $Id sh -c ($probe.Replace("`r", ''))
    $users = docker exec $Id rabbitmqctl -q list_users --formatter json | ConvertFrom-Json -NoEnumerate
    if ($users.Count -ne 1 -or $users[0].user -ne 'accordry' -or $users[0].tags.Count) {
        throw 'Expected only the unprivileged RabbitMQ account.'
    }
    $permissions = docker exec $Id rabbitmqctl -q list_permissions -p accordry --formatter json |
        ConvertFrom-Json -NoEnumerate
    if ($permissions.Count -ne 1 -or $permissions[0].user -ne 'accordry' -or
        $permissions[0].configure -ne '^$' -or $permissions[0].read -ne '^$' -or $permissions[0].write -ne '^$') {
        throw 'Expected no RabbitMQ resource grants before application integration.'
    }
}

$replicas = @(docker @compose ps -q api)
if ($replicas.Count -ne 2) { throw 'Expected two Redis clients.' }
$clients = @(docker inspect --format '{{.Id}}' @replicas)
$redis = Get-HealthyContainer redis
$rabbit = Get-HealthyContainer rabbitmq
Assert-Isolation $redis redis redis-password $clients
Assert-Isolation $rabbit rabbitmq rabbitmq-data
Test-RedisAccess $redis.Id
Test-RabbitAccess $rabbit.Id
Write-Host 'Verified Redis and RabbitMQ isolation, authenticated access and rejection of unauthorised requests.'
