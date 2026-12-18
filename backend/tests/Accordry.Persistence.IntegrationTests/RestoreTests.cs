using Accordry.Api.IntegrationTests;
using Accordry.Migrator.Migrations;
using Accordry.Persistence.IntegrationTests.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace Accordry.Persistence.IntegrationTests;

public sealed class RestoreTests
{
    [Fact]
    public async Task RestorePreservesMigrationHistoryAndOnlyCommittedRows()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext source = fixture.CreateContext();
        await DatabaseMigration.ApplyAsync(source, fixture.Keys, token);
        IEnumerable<string> history = await source.Database.GetAppliedMigrationsAsync(token);
        Assert.NotEmpty(history);

        await WriteTestRowsAsync(fixture.MigratorConnectionString, token);
        await AssertCommittedDataAsync(fixture.MigratorConnectionString, token);

        // The original database is ready. Prove the API actually targets the separate copy.
        var runtime = new NpgsqlConnectionStringBuilder(fixture.ApiConnectionString) { Database = "restored" };
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        Dictionary<string, string> settings = redis.ApiSettings(fixture.CertificatePath);
        await using var api = new ApiProcess(runtime.ConnectionString, settings);
        Uri address = await api.GetAddressAsync(token);
        using HttpClient client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        await Readiness.AssertAsync(client, address, false, token);

        string restored = await fixture.RestoreCopyAsync(token);
        await using var copy = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(restored).Options);
        Assert.Equal("restored", copy.Database.GetDbConnection().Database);
        Assert.Equal(history, await copy.Database.GetAppliedMigrationsAsync(token));
        await AssertCommittedDataAsync(restored, token);
        await Readiness.AssertAsync(client, address, true, token);
    }

    private static async Task WriteTestRowsAsync(string connectionString, CancellationToken token)
    {
        await using var db = new ProbeContext(connectionString);
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(token);
        await using (IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
        {
            db.Add(new Probe { Id = 1 });
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }

        await using IDbContextTransaction rollback = await db.Database.BeginTransactionAsync(token);
        db.Add(new Probe { Id = 2 });
        await db.SaveChangesAsync(token);
        Assert.True(await db.Set<Probe>().AnyAsync(row => row.Id == 2, token));
        await rollback.RollbackAsync(token);
    }

    private static async Task AssertCommittedDataAsync(string connectionString, CancellationToken token)
    {
        await using var db = new ProbeContext(connectionString);
        Probe row = Assert.Single(await db.Set<Probe>().ToListAsync(token));
        Assert.Equal(1, row.Id);
    }
}
