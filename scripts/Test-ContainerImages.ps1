#Requires -Version 7.4
<#
.SYNOPSIS
    Scans the stack images without granting the scanner Docker access.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ApiImage,
    [Parameter(Mandatory)][string] $ProxyImage,
    [Parameter(Mandatory)][string] $MigratorImage,
    [Parameter(Mandatory)][string] $WorkerImage,
    [Parameter(Mandatory)][string] $PostgresImage,
    [Parameter(Mandatory)][string] $RedisImage,
    [Parameter(Mandatory)][string] $RabbitImage,
    [Parameter(Mandatory)][string] $MailpitImage
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

# Verify new digests with Cosign against aquasecurity/trivy's tagged release workflow.
$scanner = 'ghcr.io/aquasecurity/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36'
$runId = [guid]::NewGuid().ToString('N')
$label = "dev.accordry.scan=$runId"
$cache = "accordry-db-$runId"
$work = Join-Path $PSScriptRoot "../artifacts/trivy-$runId"
$directory = $null
$runtime = @(
    'run', '--rm', '--label', $label, '--read-only', '--cap-drop=ALL', '--security-opt=no-new-privileges',
    '--tmpfs', '/tmp:rw,noexec,nosuid,nodev,size=512m', '--volume', "${cache}:/cache"
)
$options = @('image', '--cache-dir', '/cache', '--no-progress', '--disable-telemetry')

function Write-ScanDiagnostic([string] $Message) {
    # Remove this fallback when Trivy includes Alpine 3.25 in its EOL table.
    if ($Message -match '\bWARN\s+This OS version is not on the EOL list\s+family="alpine" version="3\.25"\s*$') {
        $endOfSupport = [DateTimeOffset]'2028-11-01T00:00:00Z'
        if ([DateTimeOffset]::UtcNow -ge $endOfSupport) {
            throw 'Alpine 3.25 has reached its end of support.'
        }
        Write-Host 'Alpine 3.25 support checked against https://alpinelinux.org/releases/ (ends 2028-11-01).'
        return
    }

    Write-Host $Message
}

function Test-Image([string] $Name, [string] $Image) {
    docker image save --output $archive $Image
    if (!$IsWindows) {
        # Linux Docker saves as the runner (0600). Only the file is mounted into the unprivileged scanner.
        [IO.File]::SetUnixFileMode($archive, [IO.UnixFileMode]'UserRead, GroupRead, OtherRead')
    }
    $scan = @(
        '--network', 'none', '--mount', "type=bind,source=$archive,target=/image.tar,readonly",
        $scanner
    )
    $arguments = @(
        '--input', '/image.tar', '--format', 'json', '--list-all-pkgs', '--scanners', 'vuln',
        '--offline-scan', '--skip-db-update', '--skip-java-db-update', '--exit-on-eol', '1'
    )
    $report = docker @runtime @scan @options @arguments 2>&1 | ForEach-Object {
        if ($_ -is [System.Management.Automation.ErrorRecord]) {
            Write-ScanDiagnostic $_.ToString()
        }
        else {
            $_
        }
    } | ConvertFrom-Json -Depth 100

    $packages = @($report.Results | Where-Object Class -eq 'os-pkgs' | ForEach-Object Packages)
    if (!$report.Metadata.OS.Family -or !$packages.Count) {
        throw "$Name scan returned no operating system inventory."
    }

    if ($Name -in 'API', 'Migrator', 'Worker' -and 'dotnet-core' -notin $report.Results.Type) {
        throw "Trivy did not detect the .NET runtime in $Name."
    }

    Write-Host "$Name ($($report.Metadata.OS.Family)) - $($packages.Count) OS packages"
    $findings = @($report.Results.Vulnerabilities | Where-Object Severity -In 'HIGH', 'CRITICAL')
    foreach ($finding in $findings) {
        Write-Host "$($finding.Severity) $($finding.VulnerabilityID) $($finding.PkgName) $($finding.InstalledVersion) fix=$($finding.FixedVersion)"
    }

    Remove-Item -LiteralPath $archive -Force
    return @($findings | Where-Object FixedVersion).Count
}

$failure = $null
try {
    $directory = New-Item -ItemType Directory -Path $work
    $archive = Join-Path $directory.FullName 'image.tar'
    if (!$IsWindows) {
        [IO.File]::SetUnixFileMode($directory.FullName, [IO.UnixFileMode]'UserRead, UserWrite, UserExecute')
    }
    docker volume create --label $label $cache | Out-Null
    # Trivy writes progress to stderr. Keep it out of the thread job's error stream.
    docker @runtime $scanner @options --download-db-only 2>&1 | ForEach-Object { Write-Host $_ }
    $fixed = Test-Image 'API' $ApiImage
    $fixed += Test-Image 'Migrator' $MigratorImage
    $fixed += Test-Image 'Worker' $WorkerImage
    $fixed += Test-Image 'PostgreSQL' $PostgresImage
    $fixed += Test-Image 'HAProxy' $ProxyImage
    $fixed += Test-Image 'Redis' $RedisImage
    $fixed += Test-Image 'RabbitMQ' $RabbitImage
    $fixed += Test-Image 'Mailpit' $MailpitImage
    if ($fixed) {
        throw "Found $fixed high or critical vulnerabilities with available fixes."
    }
}
catch {
    $failure = $_
    throw
}
finally {
    $cleanupErrors = @()
    try {
        # An interrupted Docker client can leave a running scanner attached to the volume.
        $containers = @(docker container ls -aq --filter "label=$label")
        if ($containers) {
            docker container rm --force --volumes @containers | Out-Null
        }
    }
    catch {
        $cleanupErrors += $_.Exception.Message
    }
    try {
        if ($cache -in @(docker volume ls -q --filter "label=$label")) {
            docker volume rm $cache | Out-Null
        }
    }
    catch {
        $cleanupErrors += $_.Exception.Message
    }
    try {
        if ($directory) {
            # An interrupted image export may leave a partial file instead of image.tar.
            foreach ($file in Get-ChildItem -LiteralPath $directory.FullName -File -Force) {
                Remove-Item -LiteralPath $file.FullName -Force
            }
            [IO.Directory]::Delete($directory.FullName)
        }
    }
    catch {
        $cleanupErrors += $_.Exception.Message
    }
    if ($cleanupErrors) {
        if (!$failure) { throw ($cleanupErrors -join ', ') }
        Write-Warning ($cleanupErrors -join ', ')
    }
}
