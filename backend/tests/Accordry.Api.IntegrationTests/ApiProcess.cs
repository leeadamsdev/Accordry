using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Npgsql;

namespace Accordry.Api.IntegrationTests;

internal sealed class ApiProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Action<string>? _onLog;
    private readonly string? _temporaryCertificate;
    private Task _drainOutput = Task.CompletedTask;

    public ApiProcess(string? database = null, IReadOnlyDictionary<string, string>? environment = null, Action<string>? onLog = null)
    {
        _onLog = onLog;
        string scheme = environment?.ContainsKey("Kestrel__Certificates__Default__Path") == true ? "https" : "http";
        var startInfo = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "Accordry.Api.dll", "--urls", $"{scheme}://127.0.0.1:0" },
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };

        // Ambient endpoint and logging overrides can expose a test listener or hide its address.
        startInfo.Environment.Clear();
        string[] runtimeKeys = ["PATH", "DOTNET_ROOT", "SystemRoot", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE"];
        foreach (string key in runtimeKeys)
        {
            if (Environment.GetEnvironmentVariable(key) is string value)
            {
                startInfo.Environment[key] = value;
            }
        }

        ConfigureDependencies(startInfo, database);
        if (environment is not null)
        {
            foreach ((string key, string value) in environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        if (!startInfo.Environment.ContainsKey("DataProtection__CertificatePath"))
        {
            _temporaryCertificate = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pfx");
            startInfo.Environment["DataProtection__CertificatePath"] = _temporaryCertificate;
        }

        _process = Start(startInfo);
    }

    private static void ConfigureDependencies(ProcessStartInfo startInfo, string? database)
    {
        // The fast suite runs without dependencies. Never inherit a developer's connections.
        var connection = new NpgsqlConnectionStringBuilder(database ?? string.Empty);
        startInfo.Environment["Database__Host"] = "127.0.0.1";
        if (database is not null)
        {
            startInfo.Environment["Database__Name"] = connection.Database;
        }

        startInfo.Environment["Database__Port"] = database is null ? "1" : connection.Port.ToString(CultureInfo.InvariantCulture);
        startInfo.Environment["Database__SslMode"] = "Disable";
        startInfo.Environment["Database__Password"] = connection.Password ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        startInfo.Environment["Redis__Host"] = "127.0.0.1";
        startInfo.Environment["Redis__Port"] = "1";
        startInfo.Environment["Redis__TimeoutMilliseconds"] = "100";
        startInfo.Environment["Redis__Password"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    }

    private Process Start(ProcessStartInfo startInfo)
    {
        try
        {
            if (_temporaryCertificate is not null)
            {
                CreateTestCertificate(_temporaryCertificate);
            }

            return Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the API.");
        }
        catch
        {
            DeleteTestCertificate();
            throw;
        }
    }

    internal static void CreateTestCertificate(string path)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        stream.Write(certificate.Export(X509ContentType.Pfx));
    }

    private void DeleteTestCertificate()
    {
        if (_temporaryCertificate is not null)
        {
            File.Delete(_temporaryCertificate);
        }
    }

    public async Task<Uri> GetAddressAsync(CancellationToken cancellationToken)
    {
        // Let Kestrel reserve the port atomically, then use its structured startup event.
        while (await _process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            _onLog?.Invoke(line);
            using var entry = JsonDocument.Parse(line);
            JsonElement log = entry.RootElement;
            if (log.GetProperty("Category").GetString() == "Microsoft.Hosting.Lifetime"
                && log.GetProperty("State").TryGetProperty("address", out JsonElement address)
                && Uri.TryCreate(address.GetString(), UriKind.Absolute, out Uri? uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.Host == "127.0.0.1")
            {
                // Keep the output pipe flowing for the rest of the child process's lifetime.
                _drainOutput = DrainOutputAsync();
                return uri;
            }
        }

        throw new InvalidOperationException("The API closed its output before reporting a loopback address.");
    }

    private async Task DrainOutputAsync()
    {
        while (await _process.StandardOutput.ReadLineAsync() is { } line)
        {
            _onLog?.Invoke(line);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync();
        }
        finally
        {
            DeleteTestCertificate();
        }
    }

    private async Task StopAsync()
    {
        using (_process)
        using (_process.StandardOutput)
        {
            if (!_process.HasExited)
            {
                _process.Kill();
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _process.WaitForExitAsync(timeout.Token);
            await _drainOutput.WaitAsync(timeout.Token);
        }
    }
}
