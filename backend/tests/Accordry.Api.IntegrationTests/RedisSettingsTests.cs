using System.Security.Cryptography;
using StackExchange.Redis;
using Xunit;

namespace Accordry.Api.IntegrationTests;

public sealed class RedisSettingsTests
{
    [Fact]
    public async Task DefaultsRequireTlsAndRejectCommandsWhileDisconnected()
    {
        var redis = new RedisSettings { Host = "localhost", Password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) };
        ConfigurationOptions options = await redis.GetOptionsAsync();
        Assert.True(options.Ssl);
        Assert.False(options.BacklogPolicy.QueueWhileDisconnected);
    }

    [Fact]
    public async Task RedisRejectsAnEmptyPasswordFile()
    {
        string path = Path.GetTempFileName();
        try
        {
            var settings = new RedisSettings { Host = "localhost", PasswordFile = path };
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(settings.GetOptionsAsync);
            Assert.Equal("Empty Redis password.", error.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task RedisRejectsMissingOrAmbiguousCredentialsAndInvalidConnectionSettings()
    {
        var missing = new RedisSettings { Host = "localhost" };
        var both = new RedisSettings { Host = "localhost", Password = "unused", PasswordFile = "unused" };
        var invalid = new RedisSettings { Host = "localhost", TimeoutMilliseconds = 0, Password = "unused" };
        await Assert.ThrowsAsync<InvalidOperationException>(missing.GetOptionsAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(both.GetOptionsAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(invalid.GetOptionsAsync);
    }
}
