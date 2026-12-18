using Accordry.Persistence;
using Npgsql;
using Xunit;

namespace Accordry.Api.IntegrationTests;

public sealed class DatabaseSettingsTests
{
    [Fact]
    public async Task CredentialsMustHaveExactlyOneSource()
    {
        var missing = new DatabaseSettings { Host = "localhost" };
        var conflicting = new DatabaseSettings { Host = "localhost", Password = "unused", PasswordFile = "unused" };

        await AssertInvalidAsync(missing);
        await AssertInvalidAsync(conflicting);
    }

    [Fact]
    public async Task InvalidLimitsAndUnverifiedTlsFailBeforeConnecting()
    {
        await AssertInvalidAsync(new DatabaseSettings { Host = "localhost", Password = "unused", PoolSize = 0 });
        await AssertInvalidAsync(new DatabaseSettings { Host = "localhost", Password = "unused", CommandTimeoutSeconds = 0 });
        await AssertInvalidAsync(new DatabaseSettings { Host = "localhost", Password = "unused", SslMode = SslMode.Prefer });
    }

    [Theory]
    [InlineData(45, 20)]
    [InlineData(3, 3)]
    public async Task MigrationBudgetOnlyShortensConnectionTimeout(int configured, int expected)
    {
        var settings = new DatabaseSettings { Host = "localhost", Password = "unused", ConnectTimeoutSeconds = configured };
        await using NpgsqlDataSource source = await settings.CreateDataSourceAsync(
            DatabaseMigration.Owner, TestContext.Current.CancellationToken, maxConnectTimeoutSeconds: 20);

        var connection = new NpgsqlConnectionStringBuilder(source.ConnectionString);
        Assert.Equal(expected, connection.Timeout);
    }

    private static async Task AssertInvalidAsync(DatabaseSettings settings)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using NpgsqlDataSource source = await settings.CreateDataSourceAsync("accordry_api", TestContext.Current.CancellationToken);
        });
    }
}
