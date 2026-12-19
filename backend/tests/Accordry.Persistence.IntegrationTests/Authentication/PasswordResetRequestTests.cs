using Accordry.Migrator.Migrations;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.Messaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Accordry.Persistence.IntegrationTests.Authentication.AuthHttp;

namespace Accordry.Persistence.IntegrationTests.Authentication;

public sealed class PasswordResetRequestTests
{
    [Fact]
    public async Task ConcurrentRequestsShareTheCooldownAndSupersedeOnlyAfterItElapses()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        Account account = await AddAccountAsync(admin, token);
        var keys = new EphemeralDataProtectionProvider();
        await using AccordryDbContext first = Connect(postgres.ApiConnectionString);
        await using AccordryDbContext second = Connect(postgres.ApiConnectionString);
        bool[] results = await Task.WhenAll(QueueAsync(first, account, keys, token), QueueAsync(second, account, keys, token));
        Assert.Single(results, queued => queued);
        var broker = new DeliveryOutbox(admin);
        Guid original = (await admin.Set<PendingPasswordReset>().SingleAsync(token)).DeliveryId;
        Assert.Equal(original, (await broker.ClaimAsync(token))?.Id);
        Assert.Equal(ReceiptResult.Ready, await broker.AcceptAsync(original, token));

        Account current = await second.Users.AsNoTracking().SingleAsync(token);
        await using AccordryDbContext retry = Connect(postgres.ApiConnectionString);
        Assert.False(await QueueAsync(retry, current, keys, token));
        Assert.Equal(original, (await admin.Set<OutboxEntry>().SingleAsync(token)).Id);
        await admin.Set<PendingPasswordReset>().ExecuteUpdateAsync(update =>
            update.SetProperty(item => item.RequestedAt, DateTimeOffset.UtcNow.AddMinutes(-2)), token);
        Assert.True(await QueueAsync(retry, current, keys, token));
        Guid replacement = await admin.Set<PendingPasswordReset>().Select(item => item.DeliveryId).SingleAsync(token);
        Assert.NotEqual(original, replacement);
        Assert.Equal(2, await admin.Set<AuthenticationEvent>().CountAsync(token));

        await using AccordryDbContext worker = Connect(await postgres.GetWorkerConnectionStringAsync(token));
        var emails = new EmailOutbox(worker);
        Assert.Null(await emails.ClaimAsync(token));
        Assert.Equal(EmailState.Superseded, (await broker.FindAsync(original, token))?.EmailState);
        Assert.Equal(replacement, (await broker.ClaimAsync(token))?.Id);
        Assert.Equal(ReceiptResult.Ready, await broker.AcceptAsync(replacement, token));
        EmailClaim? claim = await emails.ClaimAsync(token);
        Assert.NotNull(claim);
        Assert.Equal(EmailKind.PasswordReset, claim.Open(keys).Kind);
        Assert.True(await emails.CompleteAsync(claim, EmailOutcome.Rejected, token));
        Assert.Equal(replacement, Assert.Single(await broker.FailedIdsAsync(token)));
        await second.Set<PendingPasswordReset>().ExecuteDeleteAsync(token);
        Assert.Empty(await broker.FailedIdsAsync(token));
        Assert.False(await broker.ReplayAsync(replacement, claim.ClaimId, "operator", token));
    }

    [Fact]
    public async Task StaleAccountOrFailedDeliveryCannotLeaveAPendingResetOrAuditEvent()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        Account account = await AddAccountAsync(admin, token);
        var keys = new EphemeralDataProtectionProvider();
        await using AccordryDbContext api = Connect(postgres.ApiConnectionString);
        var requests = new PasswordResetRequests(api);
        Assert.False(await requests.TryQueueAsync(account, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-1),
            "expired-token", keys, token));
        await admin.Users.ExecuteUpdateAsync(update => update.SetProperty(user => user.DisabledAt, DateTimeOffset.UtcNow), token);
        Assert.False(await QueueAsync(api, account, keys, token));
        await admin.Users.ExecuteUpdateAsync(update => update.SetProperty(user => user.DisabledAt, (DateTimeOffset?)null), token);
        var duplicate = Guid.NewGuid();
        new DeliveryOutbox(admin).Enqueue(duplicate, DateTimeOffset.UtcNow.AddMinutes(30));
        await admin.SaveChangesAsync(token);
        await Assert.ThrowsAsync<DbUpdateException>(() => requests.TryQueueAsync(account, duplicate,
            DateTimeOffset.UtcNow.AddMinutes(30), "test-reset-token", keys, token));
        Assert.False(await admin.Set<PendingPasswordReset>().AnyAsync(token));
        Assert.False(await admin.Set<AuthenticationEvent>().AnyAsync(token));
        Assert.Equal(account.ConcurrencyStamp, await admin.Users.Select(user => user.ConcurrencyStamp).SingleAsync(token));
    }

    private static Task<bool> QueueAsync(AccordryDbContext db, Account account, IDataProtectionProvider keys, CancellationToken token)
    {
        return new PasswordResetRequests(db).TryQueueAsync(account, Guid.NewGuid(),
            DateTimeOffset.UtcNow.AddMinutes(30), "test-reset-token", keys, token);
    }

    private static AccordryDbContext Connect(string connection)
    {
        return new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>().UseNpgsql(connection).Options);
    }

    private static async Task<Account> AddAccountAsync(AccordryDbContext db, CancellationToken token)
    {
        var account = new Account
        {
            Id = Guid.NewGuid(),
            UserName = "owner",
            NormalizedUserName = "OWNER",
            Email = "owner@example.test",
            NormalizedEmail = "OWNER@EXAMPLE.TEST",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString("N")
        };
        db.Add(account);
        await db.SaveChangesAsync(token);
        return account;
    }
}
