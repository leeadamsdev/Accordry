using Accordry.Worker;
using RabbitMQ.Client;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Messaging;

public sealed class RabbitSettingsTests
{
    [Fact]
    public async Task WorkerUsesTlsAndItsOwnIdentityByDefault()
    {
        var settings = new RabbitSettings { Host = "broker.example.test", Password = Guid.NewGuid().ToString("N") };
        ConnectionFactory factory = await settings.CreateFactoryAsync(TestContext.Current.CancellationToken);
        Assert.Equal(5671, factory.Port);
        Assert.True(factory.Ssl.Enabled);
        Assert.Equal(settings.Host, factory.Ssl.ServerName);
        Assert.Equal("accordry_worker", factory.UserName);
        Assert.Equal("accordry", factory.VirtualHost);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(" ", null)]
    [InlineData("unused", "unused")]
    public async Task MissingOrConflictingCredentialsAreRejected(string? password, string? file)
    {
        var settings = new RabbitSettings { Host = "broker.example.test", Password = password, PasswordFile = file };
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.CreateFactoryAsync(TestContext.Current.CancellationToken));
    }
}
