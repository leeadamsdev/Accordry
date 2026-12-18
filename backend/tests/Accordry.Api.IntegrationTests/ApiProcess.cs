using System.Diagnostics;
using System.Text.Json;

namespace Accordry.Api.IntegrationTests;

internal sealed class ApiProcess : IAsyncDisposable
{
    private readonly Process _process;
    private Task _drainOutput = Task.CompletedTask;

    public ApiProcess()
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "Accordry.Api.dll", "--urls", "http://127.0.0.1:0" },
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

        _process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the API.");
    }

    public async Task<Uri> GetAddressAsync(CancellationToken cancellationToken)
    {
        // Let Kestrel reserve the port atomically, then use its structured startup event.
        while (await _process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            using var entry = JsonDocument.Parse(line);
            JsonElement log = entry.RootElement;
            if (log.GetProperty("Category").GetString() == "Microsoft.Hosting.Lifetime"
                && log.GetProperty("State").TryGetProperty("address", out JsonElement address)
                && Uri.TryCreate(address.GetString(), UriKind.Absolute, out Uri? uri)
                && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1")
            {
                // Keep the output pipe flowing for the rest of the child process's lifetime.
                _drainOutput = _process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
                return uri;
            }
        }

        throw new InvalidOperationException("The API closed its output before reporting a loopback address.");
    }

    public async ValueTask DisposeAsync()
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
