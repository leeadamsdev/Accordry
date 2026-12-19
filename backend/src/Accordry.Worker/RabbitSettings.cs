using RabbitMQ.Client;

namespace Accordry.Worker;

internal sealed class RabbitSettings
{
    public string? Host { get; init; }
    public int? Port { get; init; }
    public bool Tls { get; init; } = true;
    public string? Password { get; init; }
    public string? PasswordFile { get; init; }
    public int TimeoutSeconds { get; init; } = 5;
    public int PollMilliseconds { get; init; } = 1000;

    public async Task<ConnectionFactory> CreateFactoryAsync(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(Host) || Port is < 1 or > 65535
            || TimeoutSeconds is < 1 or > 10 || PollMilliseconds is < 100 or > 10000)
        {
            throw new InvalidOperationException("Invalid RabbitMQ host, port, timeout or polling interval.");
        }

        if (string.IsNullOrWhiteSpace(Password) == string.IsNullOrWhiteSpace(PasswordFile))
        {
            throw new InvalidOperationException("Configure exactly one RabbitMQ password or password file.");
        }

        string? password = string.IsNullOrWhiteSpace(PasswordFile)
            ? Password
            : (await File.ReadAllTextAsync(PasswordFile, token)).TrimEnd('\r', '\n');
        var timeout = TimeSpan.FromSeconds(TimeoutSeconds);
        return new ConnectionFactory
        {
            HostName = Host,
            Port = Port ?? (Tls ? 5671 : 5672),
            Ssl = new SslOption { Enabled = Tls, ServerName = Host },
            VirtualHost = "accordry",
            UserName = "accordry_worker",
            Password = string.IsNullOrWhiteSpace(password)
                ? throw new InvalidOperationException("Empty RabbitMQ password.")
                : password,
            RequestedConnectionTimeout = timeout,
            HandshakeContinuationTimeout = timeout,
            ContinuationTimeout = timeout,
            RequestedHeartbeat = TimeSpan.FromSeconds(10),
            // Each connection has one recovery loop, including the initial connection attempt.
            AutomaticRecoveryEnabled = false
        };
    }
}
