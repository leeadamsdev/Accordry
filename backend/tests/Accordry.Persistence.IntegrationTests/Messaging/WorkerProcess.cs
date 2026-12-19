using System.Diagnostics;
using System.Globalization;
using Npgsql;

namespace Accordry.Persistence.IntegrationTests.Messaging;

internal sealed class WorkerProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _output;

    public WorkerProcess(string database, RabbitMqFixture broker, MailpitFixture inbox, string? collector = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "Accordry.Worker.dll" },
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };

        start.Environment.Clear();
        string[] runtimeKeys = ["PATH", "DOTNET_ROOT", "SystemRoot", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE"];
        foreach (string key in runtimeKeys)
        {
            if (Environment.GetEnvironmentVariable(key) is string value)
            {
                start.Environment[key] = value;
            }
        }

        var connection = new NpgsqlConnectionStringBuilder(database);
        start.Environment["Database__Host"] = "127.0.0.1";
        start.Environment["Database__Name"] = connection.Database;
        start.Environment["Database__Port"] = connection.Port.ToString(CultureInfo.InvariantCulture);
        start.Environment["Database__SslMode"] = "Disable";
        start.Environment["Database__Password"] = connection.Password;
        start.Environment["RabbitMQ__Host"] = "127.0.0.1";
        start.Environment["RabbitMQ__Port"] = broker.Port.ToString(CultureInfo.InvariantCulture);
        start.Environment["RabbitMQ__Tls"] = "false";
        start.Environment["RabbitMQ__Password"] = broker.Password;
        start.Environment["RabbitMQ__PollMilliseconds"] = "100";
        start.Environment["Smtp__Host"] = "127.0.0.1";
        start.Environment["Smtp__Port"] = inbox.Port.ToString(CultureInfo.InvariantCulture);
        start.Environment["Smtp__Security"] = "Local";
        start.Environment["Smtp__From"] = "no-reply@accordry.test";
        start.Environment["Smtp__PublicOrigin"] = "https://app.example.test";
        start.Environment["Smtp__KeyDirectory"] = inbox.Keys.FullName;
        if (collector is not null)
        {
            start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector;
            start.Environment["OTEL_BSP_SCHEDULE_DELAY"] = "100";
            start.Environment["OTEL_METRIC_EXPORT_INTERVAL"] = "100";
        }

        _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start worker.");
        _output = ReadOutputAsync();
    }

    public Task WaitUntilReadyAsync(CancellationToken token)
    {
        return _ready.Task.WaitAsync(TimeSpan.FromSeconds(45), token);
    }

    private async Task ReadOutputAsync()
    {
        while (await _process.StandardOutput.ReadLineAsync() is { } line)
        {
            if (line.Contains("Delivery worker ready", StringComparison.Ordinal))
            {
                _ready.TrySetResult();
            }
        }

        _ready.TrySetException(new InvalidOperationException("The worker exited before connecting."));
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
            await _output.WaitAsync(timeout.Token);
        }
    }
}
