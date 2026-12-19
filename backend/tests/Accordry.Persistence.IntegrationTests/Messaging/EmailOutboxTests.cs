using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Accordry.Migrator.Migrations;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.Messaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Messaging;

public sealed class EmailOutboxTests
{
    [Fact]
    public async Task UpgradePreservesAnAlreadyQueuedVerificationWithItsOriginalProtectionPurpose()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        var keys = new EphemeralDataProtectionProvider();
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        Guid id = await QueueAsync(admin, keys, token);
        // Remove the new column on this isolated database to exercise the populated 05.3 schema.
        await using (var previous = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(postgres.MigratorConnectionString).Options))
        {
            await previous.Database.MigrateAsync("20261219134900_PendingEmailVerification", token);
            byte[] original = keys.CreateProtector("Verification.v1", id.ToString("N")).Protect(
                JsonSerializer.SerializeToUtf8Bytes(new { MailpitFixture.Recipient, Token = "legacy-token" }));
            Assert.Equal(1, await previous.Set<OutboxEntry>().Where(entry => entry.Id == id)
                .ExecuteUpdateAsync(update => update.SetProperty(entry => entry.ProtectedEmail, original), token));
        }

        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        await using var worker = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(await postgres.GetWorkerConnectionStringAsync(token)).Options);
        var broker = new DeliveryOutbox(worker);
        Assert.Equal(id, (await broker.ClaimAsync(token))?.Id);
        Assert.Equal(ReceiptResult.Ready, await broker.AcceptAsync(id, token));
        EmailClaim? claim = await new EmailOutbox(worker).ClaimAsync(token);
        Assert.NotNull(claim);
        AccountEmail email = claim.Open(keys);
        Assert.Equal(EmailKind.Verification, email.Kind);
        Assert.Equal(MailpitFixture.Recipient, email.Recipient);
        Assert.Equal("legacy-token", email.Token);
    }

    [Fact]
    public async Task ReplacedVerificationIsExcludedFromFailureListingAndReplay()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext db = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(db, postgres.Keys, token);
        var broker = new DeliveryOutbox(db);
        var email = new EmailOutbox(db);
        Guid id = await QueueAsync(db, new EphemeralDataProtectionProvider(), token);
        Assert.NotNull(await broker.ClaimAsync(token));
        Assert.Equal(ReceiptResult.Ready, await broker.AcceptAsync(id, token));
        EmailClaim? claim = await email.ClaimAsync(token);
        Assert.NotNull(claim);
        Assert.True(await email.CompleteAsync(claim, EmailOutcome.Rejected, token));
        Assert.Equal(id, Assert.Single(await broker.FailedIdsAsync(token)));
        Assert.Equal(claim.ClaimId, (await broker.FindAsync(id, token))?.FailureId);

        await db.Set<PendingVerification>().ExecuteDeleteAsync(token);
        Assert.Empty(await broker.FailedIdsAsync(token));
        Assert.Null((await broker.FindAsync(id, token))?.FailureId);
        Assert.False(await broker.ReplayAsync(id, claim.ClaimId, "operator", token));
        Assert.False(await db.Set<DeliveryReplay>().AnyAsync(token));
    }

    [Fact]
    public async Task OnlyOneSenderCanClaimAndAnInterruptedSubmissionCannotBeReplayed()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        await using var worker = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(await postgres.GetWorkerConnectionStringAsync(token)).Options);
        var keys = new EphemeralDataProtectionProvider();
        Guid id = await QueueAsync(admin, keys, token);
        int interruptions = 0;
        var first = new EmailOutbox(admin, () => Interlocked.Increment(ref interruptions));
        var second = new EmailOutbox(worker, () => Interlocked.Increment(ref interruptions));
        var broker = new DeliveryOutbox(worker);
        Assert.Null(await second.ClaimAsync(token));
        Assert.Equal(id, (await broker.ClaimAsync(token))?.Id);
        Assert.Null(await second.ClaimAsync(token));
        Assert.Equal(ReceiptResult.Ready, await broker.AcceptAsync(id, token));
        EmailClaim?[] results = await Task.WhenAll(first.ClaimAsync(token), second.ClaimAsync(token));
        EmailClaim claim = Assert.Single(results.OfType<EmailClaim>());
        Assert.Equal(MailpitFixture.VerificationToken, claim.Open(keys).Token);
        Assert.Throws<CryptographicException>(() => claim.Open(new EphemeralDataProtectionProvider()));
        byte[] payload = Assert.IsType<byte[]>((await ReadAsync(admin, id, token)).ProtectedEmail);
        Assert.DoesNotContain(MailpitFixture.VerificationToken, Encoding.UTF8.GetString(payload), StringComparison.Ordinal);
        Assert.DoesNotContain(MailpitFixture.Recipient, Encoding.UTF8.GetString(payload), StringComparison.Ordinal);
        Assert.Throws<CryptographicException>(() => AccountEmail.Open(keys, Guid.NewGuid(), payload, EmailKind.Verification));
        Assert.Throws<CryptographicException>(() => AccountEmail.Open(keys, id, payload, EmailKind.PasswordReset));

        await MakeDueAsync(admin, id, token);
        Assert.Equal(0, interruptions);
        Assert.All(await Task.WhenAll(first.ClaimAsync(token), second.ClaimAsync(token)), Assert.Null);
        Assert.Equal(1, interruptions);
        Assert.False(await first.CompleteAsync(claim, EmailOutcome.TemporaryFailure, token));
        OutboxEntry row = await ReadAsync(admin, id, token);
        Assert.Equal(EmailState.Uncertain, row.EmailState);
        Assert.Null(row.ProtectedEmail);
        Assert.Equal(ReceiptResult.Duplicate, await broker.AcceptAsync(id, token));
        Assert.False(await new DeliveryOutbox(admin).ReplayAsync(id, claim.ClaimId, "operator", token));
        Assert.Null(await first.ClaimAsync(token));
    }

    [Fact]
    public async Task FailedLinksAndStandaloneNoticesRequireAnAuditedReplayToResetTheRetryBudget()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        var keys = new EphemeralDataProtectionProvider();
        Guid link = await QueueAsync(admin, keys, token);
        await AssertRetryBudgetAsync(admin, link, token);

        var notice = Guid.NewGuid();
        AccountEmail.PasswordChanged(MailpitFixture.Recipient).Enqueue(admin, keys, notice, DateTimeOffset.UtcNow.AddDays(1));
        await admin.SaveChangesAsync(token);
        await AssertRetryBudgetAsync(admin, notice, token);
    }

    private static async Task AssertRetryBudgetAsync(AccordryDbContext admin, Guid id, CancellationToken token)
    {
        var broker = new DeliveryOutbox(admin);
        var email = new EmailOutbox(admin);
        Assert.Equal(id, (await broker.ClaimAsync(token))?.Id);
        Assert.Equal(ReceiptResult.Ready, await broker.AcceptAsync(id, token));
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            await MakeDueAsync(admin, id, token);
            EmailClaim? claim = await email.ClaimAsync(token);
            Assert.NotNull(claim);
            Assert.Equal(attempt, claim.Attempt);
            Assert.True(await email.CompleteAsync(claim, EmailOutcome.TemporaryFailure, token));
            Assert.False(await email.CompleteAsync(claim, EmailOutcome.Accepted, token));
            Assert.Null(await email.ClaimAsync(token));
        }

        DeliveryStatus? failure = await broker.FindAsync(id, token);
        Assert.NotNull(failure);
        Assert.Equal(EmailState.Exhausted, failure.EmailState);
        Assert.NotNull(failure.FailureId);
        Assert.Equal(id, Assert.Single(await broker.FailedIdsAsync(token)));
        Assert.True(await broker.ReplayAsync(id, failure.FailureId.Value, "operator", token));
        Assert.False(await broker.ReplayAsync(id, failure.FailureId.Value, "operator", token));
        Assert.Equal(failure.FailureId, (await admin.Set<DeliveryReplay>().SingleAsync(row => row.DeliveryId == id, token)).Id);
        EmailClaim? retry = await email.ClaimAsync(token);
        Assert.NotNull(retry);
        Assert.Equal(1, retry.Attempt);
        Assert.True(await email.CompleteAsync(retry, EmailOutcome.Accepted, token));
        Assert.Null((await ReadAsync(admin, id, token)).ProtectedEmail);
        Assert.Equal(ReceiptResult.Duplicate, await broker.AcceptAsync(id, token));
        Assert.Null(await email.ClaimAsync(token));
    }

    [Fact]
    public async Task ExpiryRemovesUnreceivedPayloadAndUncertainOutcomesCannotHideLaterFailures()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        var broker = new DeliveryOutbox(admin);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 51; i++)
        {
            admin.Add(new OutboxEntry
            {
                Id = Guid.NewGuid(),
                CreatedAt = now,
                ReceivedAt = now,
                ExpiresAt = now.AddMinutes(1),
                State = DeliveryState.Ready,
                EmailState = EmailState.Uncertain
            });
        }

        var expired = Guid.NewGuid();
        broker.Enqueue(expired, now.AddMinutes(-1), [1], EmailKind.PasswordReset);
        await admin.SaveChangesAsync(token);
        Assert.Null(await new EmailOutbox(admin).ClaimAsync(token));
        OutboxEntry row = await ReadAsync(admin, expired, token);
        Assert.Equal(EmailState.Expired, row.EmailState);
        Assert.Null(row.ProtectedEmail);
        List<Guid> page = await broker.FailedIdsAsync(token);
        Assert.Equal(50, page.Count);
        Guid last = Assert.Single(await broker.FailedIdsAsync(token, await broker.FindAsync(page[^1], token)));
        Assert.DoesNotContain(last, page);
        Assert.Empty(await broker.FailedIdsAsync(token, await broker.FindAsync(last, token)));
    }

    private static async Task<Guid> QueueAsync(AccordryDbContext db, IDataProtectionProvider keys, CancellationToken token)
    {
        var id = Guid.NewGuid();
        var email = AccountEmail.Verification(MailpitFixture.Recipient, MailpitFixture.VerificationToken);
        var account = new Account
        {
            Id = Guid.NewGuid(),
            UserName = "owner",
            NormalizedUserName = "OWNER",
            Email = email.Recipient,
            NormalizedEmail = email.Recipient.ToUpperInvariant()
        };
        db.Users.Add(account);
        db.Add(new PendingVerification(account.Id, id, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)));
        email.Enqueue(db, keys, id, DateTimeOffset.UtcNow.AddMinutes(5));
        await db.SaveChangesAsync(token);
        return id;
    }

    private static Task<OutboxEntry> ReadAsync(AccordryDbContext db, Guid id, CancellationToken token)
    {
        return db.Set<OutboxEntry>().AsNoTracking().SingleAsync(entry => entry.Id == id, token);
    }

    private static async Task MakeDueAsync(AccordryDbContext db, Guid id, CancellationToken token)
    {
        Assert.Equal(1, await db.Set<OutboxEntry>().Where(entry => entry.Id == id).ExecuteUpdateAsync(
            update => update.SetProperty(entry => entry.EmailDueAt, DateTimeOffset.UtcNow.AddSeconds(-1)), token));
    }

    private static CancellationTokenSource CreateTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        return timeout;
    }
}
