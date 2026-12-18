#Requires -Version 7.4

function New-ProxyClient([string] $Proxy, [string] $Endpoint) {
    $directory = '/var/lib/accordry/tls'
    $bundle = "$directory/localhost.pem"
    $permissions = docker exec $Proxy stat -c '%U:%a' $directory $bundle
    if ($permissions[0] -ne 'haproxy:700' -or $permissions[1] -ne 'haproxy:600') {
        throw 'Expected TLS files private to the proxy user.'
    }

    # Extract only the public certificate from this project's container.
    $pem = docker exec $Proxy openssl x509 -in $bundle
    $bytes = [Convert]::FromBase64String(($pem -notlike '-----*') -join '')
    $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($bytes)
    $policy = [Security.Cryptography.X509Certificates.X509ChainPolicy]::new()
    $policy.TrustMode = 'CustomRootTrust'
    $null = $policy.CustomTrustStore.Add($certificate)

    $handler = [Net.Http.SocketsHttpHandler]::new()
    $handler.SslOptions.CertificateChainPolicy = $policy
    $handler.AllowAutoRedirect = $false
    $handler.UseProxy = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $client.BaseAddress = "https://$Endpoint"
    $client.Timeout = [TimeSpan]::FromSeconds(2)
    $client.DefaultRequestHeaders.ConnectionClose = $true
    return $client
}

function Assert-ProxyProblem([Net.Http.HttpResponseMessage] $Response) {
    $reader = [IO.StreamReader]::new($Response.Content.ReadAsStream())
    try {
        $problem = $reader.ReadToEnd() | ConvertFrom-Json
    }
    finally {
        $reader.Dispose()
    }
    $trace = @($Response.Headers.GetValues('X-Trace-Id'))
    if ($Response.Content.Headers.ContentType.MediaType -ne 'application/problem+json' -or
        $problem.status -ne 404 -or $problem.code -cne 'not_found' -or
        $problem.traceId -cnotmatch '^[0-9a-f]{32}$' -or $trace.Count -ne 1 -or $problem.traceId -cne $trace[0]) {
        throw 'Expected a correlated Problem Details response through HAProxy.'
    }
}

function Get-Status([string] $Path) {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $Path)
    $response = $null
    try {
        $response = $proxyClient.Send($request)
        if ($Path -eq '/unmapped' -and $response.StatusCode -eq 404) {
            Assert-ProxyProblem $response
        }
        return [int] $response.StatusCode
    }
    catch [Net.Http.HttpRequestException] {
        # Retry connection interruptions during recovery, but surface TLS failures.
        if ($_.Exception.HttpRequestError -notin 'ConnectionError', 'ResponseEnded') { throw }
        return 0
    }
    catch [OperationCanceledException], [TimeoutException] {
        return 0
    }
    finally {
        if ($response) { $response.Dispose() }
        $request.Dispose()
    }
}
