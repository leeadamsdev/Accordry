using Accordry.Migrator.Migrations;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Messaging;

public sealed class DeliveryOutboxTests
{
    [Fact]
    public async Task UpgradeRetainsAuditEventsAndSeparatesApiWorkerAndOperatorAccess()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using (AccordryDbContext baseline = Connect(postgres.MigratorConnectionString))
        {
            await baseline.Database.MigrateAsync("20261218202209_AuthenticationEvents", token);
            baseline.AddAuthenticationEvent("registration", "created", null);
            await baseline.SaveChangesAsync(token);
        }

        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        Assert.Equal("created", (await admin.Set<AuthenticationEvent>().SingleAsync(token)).Outcome);
        await using AccordryDbContext api = Connect(postgres.ApiConnectionString);
        await using AccordryDbContext worker = Connect(await postgres.GetWorkerConnectionStringAsync(token));
        var id = Guid.NewGuid();
        new DeliveryOutbox(api).Enqueue(id, DateTimeOffset.UtcNow.AddMinutes(5));
        await api.SaveChangesAsync(token);
        var outbox = new DeliveryOutbox(worker);
        Assert.Equal(id, (await outbox.ClaimAsync(token))?.Id);
        await AssertDeniedAsync(() => api.Set<OutboxEntry>().AnyAsync(token));
        await AssertDeniedAsync(() => api.Set<OutboxEntry>().ExecuteUpdateAsync(
            update => update.SetProperty(item => item.State, DeliveryState.Ready), token));
        await AssertDeniedAsync(() => worker.Users.AnyAsync(token));
        await AssertDeniedAsync(() => worker.Set<PendingVerification>().Select(item => item.AccountId).ToListAsync(token));
        await AssertDeniedAsync(() => worker.Set<PendingVerification>().ExecuteDeleteAsync(token));
        await AssertDeniedAsync(() => worker.Set<PendingPasswordReset>().Select(item => item.AccountId).ToListAsync(token));
        await AssertDeniedAsync(() => worker.Set<PendingPasswordReset>().Select(item => item.ExpiresAt).ToListAsync(token));
        await AssertDeniedAsync(() => worker.Set<PendingPasswordReset>().ExecuteDeleteAsync(token));
        await AssertDeniedAsync(() => api.Set<PendingPasswordReset>().ExecuteUpdateAsync(
            update => update.SetProperty(item => item.RequestedAt, DateTimeOffset.UtcNow), token));
        await AssertDeniedAsync(() => worker.Set<OutboxEntry>().ExecuteUpdateAsync(
            update => update.SetProperty(item => item.EmailKind, EmailKind.PasswordChanged), token));
        await AssertDeniedAsync(() => worker.DataProtectionKeys.AnyAsync(token));
        await AssertDeniedAsync(() => worker.Set<AuthenticationEvent>().AnyAsync(token));
        await AssertDeniedAsync(() => worker.Set<DeliveryReplay>().AnyAsync(token));
        await AssertDeniedAsync(() => worker.Set<OutboxEntry>().ExecuteUpdateAsync(
            update => update.SetProperty(item => item.ExpiresAt, DateTimeOffset.UtcNow.AddDays(1)), token));
        await AssertDeniedAsync(() => worker.Set<OutboxEntry>().ExecuteDeleteAsync(token));
    }

    [Fact]
    public async Task UncommittedWorkIsInvisibleAndRollbackRemovesBothTheEventAndDelivery()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        await using AccordryDbContext api = Connect(postgres.ApiConnectionString);
        await using AccordryDbContext worker = Connect(await postgres.GetWorkerConnectionStringAsync(token));
        var outbox = new DeliveryOutbox(worker);
        var id = Guid.NewGuid();
        await using (IDbContextTransaction transaction = await api.Database.BeginTransactionAsync(token))
        {
            api.AddAuthenticationEvent("registration", "created", null);
            new DeliveryOutbox(api).Enqueue(id, DateTimeOffset.UtcNow.AddMinutes(5));
            await api.SaveChangesAsync(token);
            Assert.Null(await outbox.ClaimAsync(token));
            await transaction.RollbackAsync(token);
        }

        Assert.Null(await outbox.FindAsync(id, token));
        Assert.False(await admin.Set<AuthenticationEvent>().AnyAsync(token));
        Assert.Equal(ReceiptResult.Unknown, await outbox.AcceptAsync(id, token));
    }

    [Fact]
    public async Task CompetingClaimsFenceTheStalePublisherAndReceiptsWinOnlyOnce()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        string connection = await postgres.GetWorkerConnectionStringAsync(token);
        await using AccordryDbContext a = Connect(connection);
        await using AccordryDbContext b = Connect(connection);
        var first = new DeliveryOutbox(a);
        var second = new DeliveryOutbox(b);
        var id = Guid.NewGuid();
        new DeliveryOutbox(admin).Enqueue(id, DateTimeOffset.UtcNow.AddMinutes(5));
        await admin.SaveChangesAsync(token);
        Assert.Equal(ReceiptResult.Unknown, await first.AcceptAsync(id, token));

        DeliveryClaim?[] claims = await Task.WhenAll(first.ClaimAsync(token), second.ClaimAsync(token));
        DeliveryClaim stale = Assert.Single(claims.OfType<DeliveryClaim>());
        Assert.Equal(id, stale.Id);
        await MakeDueAsync(admin, id, token);
        DeliveryClaim? replacement = await second.ClaimAsync(token);
        Assert.NotNull(replacement);
        Assert.NotEqual(stale.ClaimId, replacement.ClaimId);
        Assert.False(await first.ConfirmAsync(stale, token));
        Assert.False(await first.FailAsync(stale, token));

        // A consumer can commit before the publisher sees RabbitMQ's confirmation.
        ReceiptResult[] receipts = await Task.WhenAll(first.AcceptAsync(id, token), second.AcceptAsync(id, token));
        Assert.Contains(ReceiptResult.Ready, receipts);
        Assert.Contains(ReceiptResult.Duplicate, receipts);
        Assert.False(await second.ConfirmAsync(replacement, token));
        Assert.Equal(DeliveryState.Ready, (await first.FindAsync(id, token))?.State);
        Assert.Null(await first.OldestPendingAsync(token));
        Assert.Null(await second.ClaimAsync(token));
    }

    [Fact]
    public async Task ConfirmedPublicationRemainsPendingUntilReceiptAndCanRecoverFromLostDelivery()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        await using AccordryDbContext worker = Connect(await postgres.GetWorkerConnectionStringAsync(token));
        var outbox = new DeliveryOutbox(worker);
        var id = Guid.NewGuid();
        new DeliveryOutbox(admin).Enqueue(id, DateTimeOffset.UtcNow.AddMinutes(5));
        await admin.SaveChangesAsync(token);

        DeliveryClaim? claim = await outbox.ClaimAsync(token);
        Assert.NotNull(claim);
        Assert.True(await outbox.ConfirmAsync(claim, token));
        DeliveryStatus? published = await outbox.FindAsync(id, token);
        Assert.NotNull(published);
        Assert.Equal(DeliveryState.Published, published.State);
        Assert.Null(published.ReceivedAt);
        Assert.Equal(published.CreatedAt, await outbox.OldestPendingAsync(token));
        Assert.Null(await outbox.ClaimAsync(token));

        await MakeDueAsync(admin, id, token);
        DeliveryClaim? recovered = await outbox.ClaimAsync(token);
        Assert.NotNull(recovered);
        Assert.Equal(id, recovered.Id);
        Assert.NotEqual(claim.ClaimId, recovered.ClaimId);
        Assert.Equal(2, recovered.Attempt);
        Assert.True(await outbox.ConfirmAsync(recovered, token));
        Assert.Equal(ReceiptResult.Ready, await outbox.AcceptAsync(id, token));
        Assert.Equal(ReceiptResult.Duplicate, await outbox.AcceptAsync(id, token));
        Assert.Null(await outbox.ClaimAsync(token));
    }

    [Fact]
    public async Task ExpiredWorkIsRejectedAndOnlyTheFailedAttemptCanBeReplayedOnce()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        var outbox = new DeliveryOutbox(admin);
        var expired = Guid.NewGuid();
        var id = Guid.NewGuid();
        outbox.Enqueue(expired, DateTimeOffset.UtcNow.AddMinutes(-1));
        outbox.Enqueue(id, DateTimeOffset.UtcNow.AddMinutes(5));
        await admin.SaveChangesAsync(token);
        Assert.Equal(ReceiptResult.Expired, await outbox.AcceptAsync(expired, token));
        Guid failure = await ExhaustAttemptsAsync(admin, id, token);
        Assert.False(await outbox.ReplayAsync(id, Guid.NewGuid(), "operator", token));
        await using (AccordryDbContext worker = Connect(await postgres.GetWorkerConnectionStringAsync(token)))
        {
            DbUpdateException denied = await Assert.ThrowsAsync<DbUpdateException>(
                () => new DeliveryOutbox(worker).ReplayAsync(id, failure, "worker", token));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Assert.IsType<PostgresException>(denied.InnerException).SqlState);
        }

        Assert.True(await outbox.ReplayAsync(id, failure, "operator", token));
        Assert.False(await outbox.ReplayAsync(id, failure, "operator", token));
        Guid nextFailure = await ExhaustAttemptsAsync(admin, id, token);
        Assert.NotEqual(failure, nextFailure);
        Assert.False(await outbox.ReplayAsync(id, failure, "operator", token));
        DeliveryReplay audit = await admin.Set<DeliveryReplay>().SingleAsync(token);
        Assert.Equal(failure, audit.Id);
        Assert.Equal(id, audit.DeliveryId);
        Assert.Equal("operator", audit.Actor);
    }

    private static async Task<Guid> ExhaustAttemptsAsync(AccordryDbContext admin, Guid id, CancellationToken token)
    {
        var outbox = new DeliveryOutbox(admin);
        for (int i = 1; i <= 8; i++)
        {
            await MakeDueAsync(admin, id, token);
            DeliveryClaim? claim = await outbox.ClaimAsync(token);
            Assert.NotNull(claim);
            Assert.Equal(id, claim.Id);
            Assert.Equal(i, claim.Attempt);
            Assert.True(await outbox.FailAsync(claim, token));
        }

        Assert.Null(await outbox.ClaimAsync(token));
        DeliveryStatus? failed = await outbox.FindAsync(id, token);
        Assert.NotNull(failed);
        Assert.Equal(DeliveryState.Failed, failed.State);
        Assert.NotNull(failed.FailureId);
        Assert.Equal(id, Assert.Single(await outbox.FailedIdsAsync(token)));
        return failed.FailureId.Value;
    }

    private static async Task MakeDueAsync(AccordryDbContext db, Guid id, CancellationToken token)
    {
        // Advance only the lease or retry deadline, leaving ownership and state intact.
        Assert.Equal(1, await db.Set<OutboxEntry>().Where(entry => entry.Id == id).ExecuteUpdateAsync(
            update => update.SetProperty(entry => entry.AvailableAt, DateTimeOffset.UtcNow.AddSeconds(-1)), token));
    }

    private static AccordryDbContext Connect(string connection)
    {
        return new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>().UseNpgsql(connection).Options);
    }

    private static async Task AssertDeniedAsync(Func<Task> operation)
    {
        PostgresException denied = await Assert.ThrowsAsync<PostgresException>(operation);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }

    private static CancellationTokenSource CreateTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        return timeout;
    }
}
