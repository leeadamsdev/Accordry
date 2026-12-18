using System.Reflection;
using Accordry.Api.Authentication;
using StackExchange.Redis;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Authentication;

public sealed class RedisScriptTests
{
    [Fact]
    public async Task RedisCompilesEveryEmbeddedScript()
    {
        Assembly api = typeof(RedisScripts).Assembly;
        string[] scripts = [.. api.GetManifestResourceNames().Where(name => name.EndsWith(".lua", StringComparison.Ordinal))];
        Assert.NotEmpty(scripts);

        using CancellationTokenSource timeout = AuthHttp.CreateTimeout();
        CancellationToken token = timeout.Token;
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using ConnectionMultiplexer connection = await redis.ConnectAsync();
        IServer server = Assert.Single(connection.GetServers());
        foreach (string name in scripts)
        {
            using Stream? stream = api.GetManifestResourceStream(name);
            Assert.NotNull(stream);
            using var reader = new StreamReader(stream);
            string script = await reader.ReadToEndAsync(token);
            Assert.False(string.IsNullOrWhiteSpace(script), $"Empty script {name}.");

            try
            {
                byte[] digest = await server.ScriptLoadAsync(script).WaitAsync(token);
                Assert.NotEmpty(digest);
            }
            catch (RedisServerException error)
            {
                throw new InvalidDataException($"Redis rejected {name}.", error);
            }
        }
    }
}
