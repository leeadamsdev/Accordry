using System.Globalization;
using System.Security.Cryptography;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace Accordry.Persistence.IntegrationTests;

internal sealed class RedisFixture(RedisContainer container, string password) : IAsyncDisposable
{
    public RedisContainer Container { get; } = container;

    public Task<ConnectionMultiplexer> ConnectAsync()
    {
        return ConnectionMultiplexer.ConnectAsync(new ConfigurationOptions
        {
            EndPoints = { { "127.0.0.1", Container.GetMappedPublicPort(RedisBuilder.RedisPort) } },
            Password = password,
            ConnectRetry = 1,
            ConnectTimeout = 2000,
            AsyncTimeout = 2000
        });
    }

    public Dictionary<string, string> ApiSettings(string certificatePath)
    {
        return new Dictionary<string, string>
        {
            ["DataProtection__CertificatePath"] = certificatePath,
            ["Redis__Host"] = "127.0.0.1",
            ["Redis__Port"] = Container.GetMappedPublicPort(RedisBuilder.RedisPort).ToString(CultureInfo.InvariantCulture),
            ["Redis__TimeoutMilliseconds"] = "2000",
            ["Redis__User"] = "default",
            ["Redis__Password"] = password,
            ["Redis__Ssl"] = "false"
        };
    }

    public static async Task<RedisFixture> StartAsync(CancellationToken token)
    {
        string dockerfile = Path.Combine(AppContext.BaseDirectory, "redis.Dockerfile");
        string firstLine = (await File.ReadAllLinesAsync(dockerfile, token))[0];
        if (!firstLine.StartsWith("FROM redis:", StringComparison.Ordinal) ||
            !firstLine.Contains("@sha256:", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Expected a digest-pinned Redis base image.");
        }

        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        RedisContainer container = new RedisBuilder(firstLine["FROM ".Length..].Trim())
            .WithEnvironment("REDISCLI_AUTH", password)
            .WithCommand("sh", "-c", "exec redis-server --requirepass \"$REDISCLI_AUTH\" --save '' --appendonly no")
            .WithCreateParameterModifier(options =>
            {
                options.User = "redis";
                (options.HostConfig?.PortBindings?["6379/tcp"]?.Single()
                    ?? throw new InvalidOperationException("Missing Redis test port.")).HostIP = "127.0.0.1";
            })
            .Build();

        try
        {
            await container.StartAsync(token);
            return new RedisFixture(container, password);
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        return Container.DisposeAsync();
    }
}
