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

function Assert-ProxyProblem([Net.Http.HttpResponseMessage] $Response, [int] $Status, [string] $Code) {
    $reader = [IO.StreamReader]::new($Response.Content.ReadAsStream())
    try {
        $problem = $reader.ReadToEnd() | ConvertFrom-Json
    }
    finally {
        $reader.Dispose()
    }
    $trace = @($Response.Headers.GetValues('X-Trace-Id'))
    if ($Response.Content.Headers.ContentType.MediaType -ne 'application/problem+json' -or
        [int] $Response.StatusCode -ne $Status -or $problem.status -ne $Status -or $problem.code -cne $Code -or
        $problem.traceId -cnotmatch '^[0-9a-f]{32}$' -or $trace.Count -ne 1 -or $problem.traceId -cne $trace[0]) {
        throw "Expected a correlated $Status $Code through HAProxy, received $([int] $Response.StatusCode)."
    }
}

function Get-Status([string] $Path) {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $Path)
    $response = $null
    try {
        $response = $proxyClient.Send($request)
        if ($Path -eq '/unmapped' -and $response.StatusCode -eq 404) {
            Assert-ProxyProblem $response 404 'not_found'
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

function Test-ProxyAuthentication {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, '/api/v1/auth/csrf')
    $response = $null
    try {
        # The proxy must replace client-supplied forwarding information.
        $request.Headers.Add('X-Forwarded-Proto', 'http')
        $response = $proxyClient.Send($request)
        if ($response.StatusCode -ne 200 -or !$response.Headers.CacheControl.NoStore) {
            throw 'Expected an uncached CSRF token over HTTPS.'
        }
        $payload = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        if (!$payload.token) { throw 'Missing CSRF token.' }
    }
    finally {
        if ($response) { $response.Dispose() }
        $request.Dispose()
    }

    foreach ($route in 'register', 'resend-verification', 'forgot-password', 'reset-password', 'login', 'verify-email') {
        $fields = @{ email = 'probe@example.test' }
        if ($route -in 'verify-email', 'reset-password') { $fields = @{ token = 'invalid' } }
        if ($route -in 'login', 'verify-email', 'reset-password') { $fields.password = [guid]::NewGuid().ToString('N') }
        $body = $fields | ConvertTo-Json
        $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, "/api/v1/auth/$route")
        $response = $null
        try {
            $request.Headers.Add('X-CSRF-Token', [string] $payload.token)
            $request.Content = [Net.Http.StringContent]::new($body, [Text.Encoding]::UTF8, 'application/json')
            $response = $proxyClient.Send($request)
            switch ($route) {
                'login' { Assert-ProxyProblem $response 401 'unauthorised' }
                'verify-email' { Assert-ProxyProblem $response 400 'invalid_verification_token' }
                default { Assert-ProxyProblem $response 403 'forbidden' }
            }
        }
        finally {
            if ($response) { $response.Dispose() }
            $request.Dispose()
        }
    }
    Write-Host 'Verified CSRF, disabled registration, resend and recovery, invalid links and sign-in rejection through HAProxy.'
}
