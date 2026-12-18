using System.Data;
using Accordry.Migrator.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Migrations;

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

        await Task.WhenAll(DatabaseMigration.ApplyAsync(first, fixture.Keys, token), DatabaseMigration.ApplyAsync(second, fixture.Keys, token));

        await using AccordryDbContext verifier = fixture.CreateContext();
        await AssertMigratedAsync(verifier, token);
        await DatabaseMigration.ApplyAsync(verifier, fixture.Keys, token);
        await AssertMigratedAsync(verifier, token);
        Assert.Single(await verifier.DataProtectionKeys.Select(key => key.Id).ToListAsync(token));
    }

    [Fact]
    public async Task UpgradePreservesExistingDataAndGrantsRuntimeAccess()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await using var baseline = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(fixture.MigratorConnectionString).Options);
        await baseline.Database.MigrateAsync("20261218151852_Baseline", token);
        await using var probe = new ProbeContext(fixture.MigratorConnectionString);
        await probe.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(token);
        probe.Add(new Probe { Id = 17 });
        await probe.SaveChangesAsync(token);

        await using AccordryDbContext migrator = fixture.CreateContext();
        await DatabaseMigration.ApplyAsync(migrator, fixture.Keys, token);
        await AssertMigratedAsync(migrator, token);
        Assert.True(await probe.Set<Probe>().AnyAsync(item => item.Id == 17, token));
        await using var runtime = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(fixture.ApiConnectionString).Options);
        Assert.False(await runtime.Users.AnyAsync(token));
    }

    [Fact]
    public async Task UnexpectedSchemaOwnerIsRejectedBeforeRecordingMigrations()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await fixture.CreateSchemaAsAdministratorAsync(token);
        await using AccordryDbContext migrator = fixture.CreateContext();

        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseMigration.ApplyAsync(migrator, fixture.Keys, token));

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
            () => DatabaseMigration.ApplyAsync(runtime, fixture.Keys, token));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        Assert.Empty(await migrator.Database.GetAppliedMigrationsAsync(token));
        await DatabaseMigration.ApplyAsync(migrator, fixture.Keys, token);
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
