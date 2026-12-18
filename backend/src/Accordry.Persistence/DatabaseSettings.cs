using Npgsql;

namespace Accordry.Persistence;

public sealed class DatabaseSettings
{
    public string? Host { get; init; }
    public int Port { get; init; } = 5432;
    public string Name { get; init; } = "accordry";
    public string? Password { get; init; }
    public string? PasswordFile { get; init; }
    public SslMode SslMode { get; init; } = SslMode.VerifyFull;
    public int PoolSize { get; init; } = 10;
    public int ConnectTimeoutSeconds { get; init; } = 3;
    public int CommandTimeoutSeconds { get; init; } = 15;

    public async Task<NpgsqlDataSource> CreateDataSourceAsync(
        string username, CancellationToken token, int maxConnectTimeoutSeconds = 60)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConnectTimeoutSeconds);
        if (string.IsNullOrWhiteSpace(Host) || string.IsNullOrWhiteSpace(Name) || Port is < 1 or > 65535
            || PoolSize is < 1 or > 100 || ConnectTimeoutSeconds is < 1 or > 60
            || CommandTimeoutSeconds is < 1 or > 600 || SslMode is not (SslMode.VerifyFull or SslMode.Disable))
        {
            throw new InvalidOperationException("Invalid Database host, name, port, pool size, timeouts or TLS mode.");
        }

        if (string.IsNullOrWhiteSpace(Password) == string.IsNullOrWhiteSpace(PasswordFile))
        {
            throw new InvalidOperationException("Configure exactly one of Database password or password file.");
        }

        string password = string.IsNullOrWhiteSpace(PasswordFile)
            ? Password ?? string.Empty
            : (await File.ReadAllTextAsync(PasswordFile, token)).TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException("Empty database password.");
        }

        var options = new NpgsqlConnectionStringBuilder
        {
            Host = Host,
            Port = Port,
            Database = Name,
            Username = username,
            Password = password,
            SslMode = SslMode,
            MaxPoolSize = PoolSize,
            Timeout = Math.Min(ConnectTimeoutSeconds, maxConnectTimeoutSeconds),
            CommandTimeout = CommandTimeoutSeconds,
            CancellationTimeout = 100,
            Timezone = "UTC"
        };
        return NpgsqlDataSource.Create(options.ConnectionString);
    }
}
