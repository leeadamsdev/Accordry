using System.Security.Cryptography;
using Accordry.Api.Authentication;
using Accordry.Migrator.Migrations;
using Accordry.Persistence.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Authentication;

public sealed class IdentityTests
{
    [Fact]
    public async Task RuntimeCanCreateAnAccountAndChangeItsPasswordAcrossScopes()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(timeout.Token);
        await MigrateAsync(fixture, timeout.Token);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AccordryDbContext>(options => options.UseNpgsql(fixture.ApiConnectionString));
        services.AddAccountIdentity();
        await using ServiceProvider provider = services.BuildServiceProvider(validateScopes: true);
        string original = NewPassword();
        string replacement = NewPassword();

        await using (AsyncServiceScope creation = provider.CreateAsyncScope())
        {
            UserManager<Account> manager = creation.ServiceProvider.GetRequiredService<UserManager<Account>>();
            var account = new Account { UserName = "alex", Email = "Alex@example.test" };
            IdentityResult created = await manager.CreateAsync(account, original);
            Assert.True(created.Succeeded);
            Assert.NotEqual(Guid.Empty, account.Id);
            Assert.False(account.EmailConfirmed);
            Assert.True(manager.Options.SignIn.RequireConfirmedEmail);

            var duplicate = new Account { UserName = "another", Email = "alex@example.test" };
            IdentityResult rejected = await manager.CreateAsync(duplicate);
            Assert.Contains(rejected.Errors, error => error.Code == nameof(IdentityErrorDescriber.DuplicateEmail));
        }

        await using (AsyncServiceScope update = provider.CreateAsyncScope())
        {
            UserManager<Account> manager = update.ServiceProvider.GetRequiredService<UserManager<Account>>();
            Account? account = await manager.FindByEmailAsync("alex@example.test");
            Assert.NotNull(account);
            Assert.True(await manager.CheckPasswordAsync(account, original));
            IdentityResult changed = await manager.ChangePasswordAsync(account, original, replacement);
            Assert.True(changed.Succeeded);
        }

        await using AsyncServiceScope verification = provider.CreateAsyncScope();
        UserManager<Account> reader = verification.ServiceProvider.GetRequiredService<UserManager<Account>>();
        Account? persisted = await reader.FindByNameAsync("alex");
        Assert.NotNull(persisted);
        Assert.False(await reader.CheckPasswordAsync(persisted, original));
        Assert.True(await reader.CheckPasswordAsync(persisted, replacement));
    }

    [Fact]
    public async Task ConcurrentInsertsWithDistinctNamesCannotShareANormalizedEmail()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await MigrateAsync(fixture, token);
        await using AccordryDbContext first = CreateRuntimeContext(fixture);
        await using AccordryDbContext second = CreateRuntimeContext(fixture);

        // Bypass Identity's pre-check to exercise the database constraint even if one insert finishes first.
        first.Users.Add(new Account
        {
            UserName = "first",
            NormalizedUserName = "FIRST",
            Email = "Alex@example.test",
            NormalizedEmail = "ALEX@EXAMPLE.TEST"
        });
        second.Users.Add(new Account
        {
            UserName = "second",
            NormalizedUserName = "SECOND",
            Email = "alex@example.test",
            NormalizedEmail = "ALEX@EXAMPLE.TEST"
        });
        await Task.WhenAll(first.Database.OpenConnectionAsync(token), second.Database.OpenConnectionAsync(token));

        DbUpdateException conflict = await Assert.ThrowsAsync<DbUpdateException>(() =>
            Task.WhenAll(first.SaveChangesAsync(token), second.SaveChangesAsync(token)));

        PostgresException violation = Assert.IsType<PostgresException>(conflict.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, violation.SqlState);
        Assert.Equal("ux_accounts_normalized_email", violation.ConstraintName);
        await using AccordryDbContext reader = CreateRuntimeContext(fixture);
        Account winner = await reader.Users.SingleAsync(token);
        Assert.Equal("ALEX@EXAMPLE.TEST", winner.NormalizedEmail);
    }

    [Fact]
    public async Task RuntimeCannotDeleteAccountsAlterStoredKeysOrCreateTables()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await MigrateAsync(fixture, token);
        await using AccordryDbContext runtime = CreateRuntimeContext(fixture);
        await using var probe = new ProbeContext(fixture.ApiConnectionString);

        await AssertDeniedAsync(() => runtime.Users.ExecuteDeleteAsync(token));
        await AssertDeniedAsync(() => runtime.DataProtectionKeys.ExecuteUpdateAsync(
            setters => setters.SetProperty(key => key.FriendlyName, "changed"), token));
        await AssertDeniedAsync(() => runtime.DataProtectionKeys.ExecuteDeleteAsync(token));
        await AssertDeniedAsync(() => probe.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(token));
    }

    private static async Task AssertDeniedAsync(Func<Task> operation)
    {
        PostgresException denied = await Assert.ThrowsAsync<PostgresException>(operation);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }

    private static async Task MigrateAsync(PostgresFixture fixture, CancellationToken token)
    {
        await using AccordryDbContext migrator = fixture.CreateContext();
        await DatabaseMigration.ApplyAsync(migrator, fixture.Keys, token);
    }

    private static AccordryDbContext CreateRuntimeContext(PostgresFixture fixture)
    {
        return new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(fixture.ApiConnectionString).Options);
    }

    private static string NewPassword()
    {
        return $"Aa1!{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}";
    }

    private static CancellationTokenSource CreateTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        return timeout;
    }
}
