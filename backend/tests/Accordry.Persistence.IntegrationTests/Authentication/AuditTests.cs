using Accordry.Migrator.Migrations;
using Accordry.Persistence.Authentication;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Authentication;

public sealed class AuditTests
{
    [Fact]
    public async Task UpgradePreservesAccountsAndOnlyGrantsAppendAccessToAuthenticationEvents()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        Guid accountId = await CreateExistingAccountAsync(fixture, token);
        await using AccordryDbContext migrator = fixture.CreateContext();
        await DatabaseMigration.ApplyAsync(migrator, fixture.Keys, token);

        DbContextOptions<AccordryDbContext> options = new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(fixture.ApiConnectionString).Options;
        await using var runtime = new AccordryDbContext(options);
        Assert.Equal(accountId, (await runtime.Users.SingleAsync(token)).Id);
        runtime.AddAuthenticationEvent("login", "authorised", accountId);
        await runtime.SaveChangesAsync(token);
        runtime.AddAuthenticationEvent("registration", "created", Guid.NewGuid());
        await new AuthenticationAudit(options).RecordAsync("login", "rejected", null, token);

        DbSet<AuthenticationEvent> events = runtime.Set<AuthenticationEvent>();
        await AssertDeniedAsync(() => events.AsNoTracking().ToListAsync(token));
        await AssertDeniedAsync(() => events.ExecuteUpdateAsync(update => update.SetProperty(e => e.Outcome, "changed"), token));
        await AssertDeniedAsync(() => events.ExecuteDeleteAsync(token));

        List<AuthenticationEvent> saved = await migrator.Set<AuthenticationEvent>().ToListAsync(token);
        Assert.All(saved, item => Assert.Equal("login", item.Action));
        AuthenticationEvent login = Assert.Single(saved, item => item.AccountId == accountId);
        Assert.NotEqual(Guid.Empty, login.Id);
        Assert.Equal("authorised", login.Outcome);
        Assert.Equal(TimeSpan.Zero, login.OccurredAt.Offset);
        AuthenticationEvent failure = Assert.Single(saved, item => item.AccountId is null);
        Assert.Equal("rejected", failure.Outcome);
    }

    private static async Task<Guid> CreateExistingAccountAsync(PostgresFixture fixture, CancellationToken token)
    {
        await using var baseline = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(fixture.MigratorConnectionString).Options);
        await baseline.Database.MigrateAsync("20261218191309_IdentityAndKeyRing", token);
        var account = new Account
        {
            UserName = "alex",
            NormalizedUserName = "ALEX",
            Email = "alex@example.test",
            NormalizedEmail = "ALEX@EXAMPLE.TEST"
        };
        baseline.Users.Add(account);
        await baseline.SaveChangesAsync(token);
        return account.Id;
    }

    private static async Task AssertDeniedAsync(Func<Task> operation)
    {
        PostgresException denied = await Assert.ThrowsAsync<PostgresException>(operation);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }
}
