using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Accordry.Persistence.IntegrationTests;

public sealed class MigrationTests
{
    [Fact]
    public async Task ConcurrentFirstMigrationsAndRepeatLeaveOneCompleteHistory()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext first = fixture.CreateContext();
        await using AccordryDbContext second = fixture.CreateContext();
        Assert.Empty(await first.Database.GetAppliedMigrationsAsync(token));

        await Task.WhenAll(DatabaseMigration.ApplyAsync(first, token), DatabaseMigration.ApplyAsync(second, token));

        await using AccordryDbContext verifier = fixture.CreateContext();
        await AssertMigratedAsync(verifier, token);
        await DatabaseMigration.ApplyAsync(verifier, token);
        await AssertMigratedAsync(verifier, token);
    }

    [Fact]
    public async Task UnexpectedSchemaOwnerIsRejectedBeforeRecordingMigrations()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await fixture.CreateSchemaAsAdministratorAsync(token);
        await using AccordryDbContext migrator = fixture.CreateContext();

        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseMigration.ApplyAsync(migrator, token));

        Assert.Empty(await migrator.Database.GetAppliedMigrationsAsync(token));
    }

    [Fact]
    public async Task RuntimeCannotMigrateAndMigratorCanRecover()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await using var runtime = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(fixture.ApiConnectionString).Options);
        await using AccordryDbContext migrator = fixture.CreateContext();
        Assert.True(await runtime.Database.CanConnectAsync(token));

        PostgresException denied = await Assert.ThrowsAsync<PostgresException>(
            () => DatabaseMigration.ApplyAsync(runtime, token));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        Assert.Empty(await migrator.Database.GetAppliedMigrationsAsync(token));
        await DatabaseMigration.ApplyAsync(migrator, token);
        await AssertMigratedAsync(migrator, token);
    }

    private static async Task AssertMigratedAsync(AccordryDbContext context, CancellationToken token)
    {
        IEnumerable<string> expected = context.Database.GetMigrations();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, await context.Database.GetAppliedMigrationsAsync(token));

        await context.Database.OpenConnectionAsync(token);
        try
        {
            using DataTable schemas = await context.Database.GetDbConnection().GetSchemaAsync("Schemata", token);
            DataRow schema = Assert.Single(schemas.Rows.Cast<DataRow>(), row => (string)row["schema_name"] == "accordry");
            Assert.Equal("accordry_migrator", schema["schema_owner"]);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static CancellationTokenSource CreateTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        return timeout;
    }
}
