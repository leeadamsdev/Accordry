using StackExchange.Redis;

namespace Accordry.Api;

internal sealed class RedisSettings
{
    public string? Host { get; init; }
    public int Port { get; init; } = 6379;
    public string User { get; init; } = "accordry";
    public string? Password { get; init; }
    public string? PasswordFile { get; init; }
    public bool Ssl { get; init; } = true;
    public int TimeoutMilliseconds { get; init; } = 2000;

    public static async Task<ConnectionMultiplexer> ConnectAsync(IConfiguration configuration)
    {
        RedisSettings settings = configuration.GetRequiredSection("Redis").Get<RedisSettings>()
            ?? throw new InvalidOperationException("Missing Redis configuration.");
        return await ConnectionMultiplexer.ConnectAsync(await settings.GetOptionsAsync());
    }

    internal async Task<ConfigurationOptions> GetOptionsAsync()
    {
        if (string.IsNullOrWhiteSpace(Host) || string.IsNullOrWhiteSpace(User) || Port is < 1 or > 65535
            || TimeoutMilliseconds is < 100 or > 10000)
        {
            throw new InvalidOperationException("Invalid Redis host, port, user or timeout.");
        }

        if (string.IsNullOrWhiteSpace(Password) == string.IsNullOrWhiteSpace(PasswordFile))
        {
            throw new InvalidOperationException("Configure exactly one Redis password or password file.");
        }

        string? password = string.IsNullOrWhiteSpace(PasswordFile)
            ? Password
            : (await File.ReadAllTextAsync(PasswordFile)).TrimEnd('\r', '\n');

        return new ConfigurationOptions
        {
            EndPoints = { { Host, Port } },
            User = User,
            Password = string.IsNullOrWhiteSpace(password)
                ? throw new InvalidOperationException("Empty Redis password.")
                : password,
            Ssl = Ssl,
            AbortOnConnectFail = false,
            BacklogPolicy = BacklogPolicy.FailFast,
            ConnectRetry = 1,
            ConnectTimeout = TimeoutMilliseconds,
            AsyncTimeout = TimeoutMilliseconds,
            IncludeDetailInExceptions = false,
            SetClientLibrary = false
        };
    }
}
