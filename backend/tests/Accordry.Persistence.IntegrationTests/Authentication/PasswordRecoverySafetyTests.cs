using System.Net;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.IntegrationTests.Health;
using Accordry.Persistence.Messaging;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Accordry.Persistence.IntegrationTests.Authentication.AuthHttp;

namespace Accordry.Persistence.IntegrationTests.Authentication;

public sealed class PasswordRecoverySafetyTests
{
    [Fact]
    public async Task MissingRecoverySchemaReturnsTheSameFailureRegardlessOfEligibility()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis, recoveryEnabled: true);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        string csrf = await GetTokenAsync(client, api.First, token);
        Credentials owner = await api.CreateAccountAsync();
        await using var previous = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(postgres.MigratorConnectionString).Options);
        await previous.Database.MigrateAsync("20261219134900_PendingEmailVerification", token);

        await AssertWriteAsync(client, api.First, "forgot-password", csrf, HttpStatusCode.ServiceUnavailable, token,
            new { owner.Email }, "service_unavailable");
        await AssertWriteAsync(client, api.Second, "forgot-password", csrf, HttpStatusCode.ServiceUnavailable, token,
            new { Credentials.Generate().Email }, "service_unavailable");
        Assert.False(await previous.Set<OutboxEntry>().AnyAsync(token));
    }

    [Fact]
    public async Task IdentityFailureRollsBackThePasswordLinkAuditAndNotificationTogether()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis, recoveryEnabled: true);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        string csrf = await GetTokenAsync(client, api.First, token);
        Credentials owner = await api.CreateAccountAsync();
        await AssertAcceptedAsync(client, api.First, csrf, owner.Email, token);
        await using AccordryDbContext db = postgres.CreateContext();
        Guid id = await db.Set<PendingPasswordReset>().Select(item => item.DeliveryId).SingleAsync(token);
        string link = await ReadLinkAsync(db, api, id, EmailKind.PasswordReset, token);
        var input = new { token = link, Credentials.Generate().Password };
        Account before = await db.Users.AsNoTracking().SingleAsync(token);

        // Identity revalidates the user after the link has been claimed. Simulate a malformed legacy account.
        await db.Users.ExecuteUpdateAsync(update => update.SetProperty(user => user.UserName, "invalid name"), token);
        await AssertWriteAsync(client, api.Second, "reset-password", csrf, HttpStatusCode.InternalServerError, token, input);
        Account after = await db.Users.AsNoTracking().SingleAsync(token);
        Assert.True(before.PasswordHash == after.PasswordHash && before.SecurityStamp == after.SecurityStamp);
        Assert.Equal(id, await db.Set<PendingPasswordReset>().Select(item => item.DeliveryId).SingleAsync(token));
        Assert.False(await db.Set<AuthenticationEvent>().AnyAsync(item => item.Action == "password_reset", token));
        Assert.False(await db.Set<OutboxEntry>().AnyAsync(item => item.EmailKind == EmailKind.PasswordChanged, token));

        await db.Users.ExecuteUpdateAsync(update => update.SetProperty(user => user.UserName, before.UserName), token);
        await AssertWriteAsync(client, api.First, "reset-password", csrf, HttpStatusCode.NoContent, token, input);
        api.AssertLogsExclude(link, input.Password, owner.Email);
    }

    [Fact]
    public async Task RecoveryHidesEligibilityAndAppliesIndependentRequestAndRedemptionBudgetsAcrossReplicas()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis, recoveryEnabled: true);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        string csrf = await GetTokenAsync(client, api.First, token);
        Credentials pending = await api.CreateAccountAsync(confirmed: false);
        Credentials disabled = await api.CreateAccountAsync();
        Credentials owner = await api.CreateAccountAsync();
        var unknown = Credentials.Generate();
        await using AccordryDbContext db = postgres.CreateContext();
        await db.Users.Where(user => user.Email == disabled.Email)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.DisabledAt, DateTimeOffset.UtcNow), token);
        await AssertWriteAsync(client, api.First, "forgot-password", null, HttpStatusCode.Forbidden, token, new { owner.Email });
        await AssertWriteAsync(client, api.Second, "forgot-password", csrf, HttpStatusCode.BadRequest, token, owner);
        await AssertAcceptedAsync(client, api.First, csrf, unknown.Email, token);
        await AssertAcceptedAsync(client, api.Second, csrf, pending.Email, token);
        await AssertAcceptedAsync(client, api.First, csrf, disabled.Email, token);
        Assert.False(await db.Set<OutboxEntry>().AnyAsync(token));
        Assert.False(await db.Set<PendingPasswordReset>().AnyAsync(token));
        await AssertAcceptedAsync(client, api.Second, csrf, $" {owner.Email.ToUpperInvariant()} ", token);
        Guid id = await db.Set<PendingPasswordReset>().Select(item => item.DeliveryId).SingleAsync(token);
        string link = await ReadLinkAsync(db, api, id, EmailKind.PasswordReset, token);
        await AssertWriteAsync(client, api.First, "forgot-password", csrf, HttpStatusCode.TooManyRequests, token, new { owner.Email });
        await AssertWriteAsync(client, api.Second, "forgot-password", csrf, HttpStatusCode.TooManyRequests, token, new { unknown.Email });

        // The IP budget counts the two requests rejected by the per-address budget too.
        for (int attempt = 7; attempt <= 11; attempt++)
        {
            HttpStatusCode expected = attempt == 11 ? HttpStatusCode.TooManyRequests : HttpStatusCode.Accepted;
            await AssertWriteAsync(client, attempt % 2 == 0 ? api.First : api.Second, "forgot-password", csrf, expected, token,
                new { Credentials.Generate().Email });
        }

        for (int attempt = 1; attempt <= 30; attempt++)
        {
            await AssertInvalidAsync(client, attempt % 2 == 0 ? api.First : api.Second, csrf, "invalid", token);
        }

        await AssertWriteAsync(client, api.Second, "reset-password", csrf, HttpStatusCode.TooManyRequests, token,
            new { token = link, Credentials.Generate().Password });
        Assert.Equal(id, await db.Set<OutboxEntry>().Select(item => item.Id).SingleAsync(token));
        await LoginAsync(client, api.First, owner, token);
        api.AssertLogsExclude(owner.Email, pending.Email, disabled.Email, unknown.Email, csrf, link);
    }

    [Fact]
    public async Task ResetRequiresTheOriginalAccountStateAndCannotSubstituteForVerificationOrBypassMfaOrLockout()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis, recoveryEnabled: true);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        string csrf = await GetTokenAsync(client, api.First, token);
        Credentials owner = await api.CreateAccountAsync();
        await using AccordryDbContext db = postgres.CreateContext();
        await AssertAcceptedAsync(client, api.First, csrf, owner.Email, token);
        Guid id = await db.Set<PendingPasswordReset>().Select(item => item.DeliveryId).SingleAsync(token);
        string reset = await ReadLinkAsync(db, api, id, EmailKind.PasswordReset, token);
        await AssertWriteAsync(client, api.Second, "register", csrf, HttpStatusCode.Accepted, token, new { Credentials.Generate().Email });
        Guid verification = await db.Set<PendingVerification>().Select(item => item.DeliveryId).SingleAsync(token);
        string verify = await ReadLinkAsync(db, api, verification, EmailKind.Verification, token);
        await AssertInvalidAsync(client, api.First, csrf, verify, token);
        await AssertWriteAsync(client, api.Second, "verify-email", csrf, HttpStatusCode.BadRequest, token,
            new { token = reset, Credentials.Generate().Password }, "invalid_verification_token");
        string altered = (reset[0] == 'a' ? "b" : "a") + reset[1..];
        await AssertInvalidAsync(client, api.Second, csrf, altered, token);
        Account account = await db.Users.SingleAsync(user => user.Email == owner.Email, token);
        await AssertChangesInvalidateLinkAsync(db, account, client, api.Second, csrf, reset, token);
        Assert.True(await db.Set<PendingVerification>().AnyAsync(token));
        Assert.Equal(id, await db.Set<PendingPasswordReset>().Select(item => item.DeliveryId).SingleAsync(token));

        await AssertRejectedLoginsPreserveLinkAsync(db, account, owner, client, api.Second, csrf, token);
        Credentials updated = owner with { Password = Credentials.Generate().Password };
        await AssertWriteAsync(client, api.First, "reset-password", csrf, HttpStatusCode.NoContent, token,
            new { token = reset, updated.Password });
        Account after = await db.Users.AsNoTracking().SingleAsync(user => user.Id == account.Id, token);
        Assert.True(after.TwoFactorEnabled);
        Assert.True(after.LockoutEnabled);
        Assert.True(after.LockoutEnd > DateTimeOffset.UtcNow);
        await AssertWriteAsync(client, api.Second, "login", csrf, HttpStatusCode.Unauthorized, token, updated);
        api.AssertLogsExclude(reset, verify, altered, updated.Password);
    }

    private static async Task AssertRejectedLoginsPreserveLinkAsync(AccordryDbContext db, Account account, Credentials owner,
        HttpClient client, Uri address, string csrf, CancellationToken token)
    {
        // A rejected login must not upgrade the legacy hash and rotate the stamp bound to the link.
        account.PasswordHash = owner.LegacyHash(account);
        account.DisabledAt = DateTimeOffset.UtcNow;
        await AssertRejectedAsync();
        account.DisabledAt = null;
        account.TwoFactorEnabled = true;
        await AssertRejectedAsync();
        account.TwoFactorEnabled = false;
        account.LockoutEnabled = true;
        account.LockoutEnd = DateTimeOffset.UtcNow.AddHours(1);
        await AssertRejectedAsync();
        account.TwoFactorEnabled = true;
        await db.SaveChangesAsync(token);

        async Task AssertRejectedAsync()
        {
            await db.SaveChangesAsync(token);
            await AssertWriteAsync(client, address, "login", csrf, HttpStatusCode.Unauthorized, token, owner);
            string? stamp = await db.Users.Where(user => user.Id == account.Id).Select(user => user.SecurityStamp).SingleAsync(token);
            Assert.True(account.SecurityStamp == stamp, "A rejected login changed the security stamp.");
        }
    }

    private static async Task AssertChangesInvalidateLinkAsync(AccordryDbContext db, Account account, HttpClient client,
        Uri address, string csrf, string reset, CancellationToken token)
    {
        string? email = account.Email;
        string? stamp = account.SecurityStamp;
        account.DisabledAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(token);
        await AssertInvalidAsync(client, address, csrf, reset, token);
        account.DisabledAt = null;
        account.EmailConfirmed = false;
        await db.SaveChangesAsync(token);
        await AssertInvalidAsync(client, address, csrf, reset, token);
        account.EmailConfirmed = true;
        account.Email = Credentials.Generate().Email;
        await db.SaveChangesAsync(token);
        await AssertInvalidAsync(client, address, csrf, reset, token);
        account.Email = email;
        account.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync(token);
        await AssertInvalidAsync(client, address, csrf, reset, token);
        account.SecurityStamp = stamp;
    }

    [Fact]
    public async Task RedisRestartPreservesTheDatabaseCooldownAndOnlyCurrentUnexpiredLinksRemainUsable()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis, recoveryEnabled: true);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        string csrf = await GetTokenAsync(client, api.First, token);
        Credentials owner = await api.CreateAccountAsync();
        Credentials other = await api.CreateAccountAsync();
        await AssertAcceptedAsync(client, api.First, csrf, owner.Email, token);
        await AssertAcceptedAsync(client, api.Second, csrf, other.Email, token);
        await using AccordryDbContext db = postgres.CreateContext();
        DbSet<PendingPasswordReset> pending = db.Set<PendingPasswordReset>();
        Guid accountId = await db.Users.Where(user => user.Email == owner.Email).Select(user => user.Id).SingleAsync(token);
        IQueryable<PendingPasswordReset> requests = pending.Where(item => item.AccountId == accountId);
        Guid original = await requests.Select(item => item.DeliveryId).SingleAsync(token);
        string oldLink = await ReadLinkAsync(db, api, original, EmailKind.PasswordReset, token);

        await redis.Container.StopAsync(token);
        await AssertWriteAsync(client, api.First, "reset-password", csrf, HttpStatusCode.ServiceUnavailable, token,
            new { token = oldLink, owner.Password });
        await AssertWriteAsync(client, api.Second, "forgot-password", csrf, HttpStatusCode.ServiceUnavailable, token, new { owner.Email });
        await redis.Container.StartAsync(token);
        // Refresh the API's Redis port in case Docker assigned another loopback port.
        await api.ReplaceFirstAsync(token);
        await Readiness.AssertAsync(client, api.First, true, token);
        await AssertAcceptedAsync(client, api.First, csrf, other.Email, token);
        Assert.Equal(2, await db.Set<OutboxEntry>().CountAsync(token));
        await requests.ExecuteUpdateAsync(update =>
            update.SetProperty(item => item.RequestedAt, DateTimeOffset.UtcNow.AddMinutes(-2)), token);
        await AssertAcceptedAsync(client, api.First, csrf, owner.Email, token);
        Guid latest = await requests.Select(item => item.DeliveryId).SingleAsync(token);
        Assert.NotEqual(original, latest);
        await AssertInvalidAsync(client, api.First, csrf, oldLink, token);
        string link = await ReadLinkAsync(db, api, latest, EmailKind.PasswordReset, token);
        await requests.ExecuteUpdateAsync(update =>
            update.SetProperty(item => item.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)), token);
        await AssertInvalidAsync(client, api.First, csrf, link, token);
        Assert.False(await db.Set<OutboxEntry>().AnyAsync(item => item.EmailKind == EmailKind.PasswordChanged, token));
        await LoginAsync(client, api.First, owner, token);
        api.AssertLogsExclude(oldLink, link, owner.Email, owner.Password);
    }

    [Fact]
    public async Task DisablingRecoveryBlocksIssuanceAndRedemptionWithoutConsumingTheLink()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis, recoveryEnabled: true);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        string csrf = await GetTokenAsync(client, api.First, token);
        Credentials owner = await api.CreateAccountAsync();
        await AssertAcceptedAsync(client, api.Second, csrf, owner.Email, token);
        await using AccordryDbContext db = postgres.CreateContext();
        Guid id = await db.Set<PendingPasswordReset>().Select(item => item.DeliveryId).SingleAsync(token);
        string link = await ReadLinkAsync(db, api, id, EmailKind.PasswordReset, token);
        await api.ReplaceFirstAsync(token, enableRecovery: false);
        await AssertWriteAsync(client, api.First, "forgot-password", csrf, HttpStatusCode.Forbidden, token, new { owner.Email });
        var input = new { token = link, Credentials.Generate().Password };
        await AssertWriteAsync(client, api.First, "reset-password", csrf, HttpStatusCode.Forbidden, token, input);
        Assert.Equal(id, await db.Set<PendingPasswordReset>().Select(item => item.DeliveryId).SingleAsync(token));
        await AssertWriteAsync(client, api.Second, "reset-password", csrf, HttpStatusCode.NoContent, token, input);
        await postgres.StopAsync(token);
        await AssertWriteAsync(client, api.Second, "forgot-password", csrf, HttpStatusCode.ServiceUnavailable, token,
            new { Credentials.Generate().Email });
        await AssertWriteAsync(client, api.Second, "reset-password", csrf, HttpStatusCode.ServiceUnavailable, token, input);
    }

    private static async Task<string> ReadLinkAsync(AccordryDbContext db, AuthReplicas api, Guid id, EmailKind kind,
        CancellationToken token)
    {
        byte[]? bytes = await db.Set<OutboxEntry>().Where(item => item.Id == id).Select(item => item.ProtectedEmail).SingleAsync(token);
        Assert.NotNull(bytes);
        var email = AccountEmail.Open(AccountEmail.CreateKeyRing(api.MailKeys, readOnly: true), id, bytes, kind);
        Assert.NotNull(email.Token);
        return email.Token;
    }

    private static async Task AssertAcceptedAsync(HttpClient client, Uri address, string csrf, string email, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "forgot-password"));
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Content = JsonContent.Create(new { email });
        using HttpResponseMessage response = await client.SendAsync(request, token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Null(response.Headers.Location);
        Assert.Empty(await response.Content.ReadAsStringAsync(token));
    }

    private static Task AssertInvalidAsync(HttpClient client, Uri address, string csrf, string code, CancellationToken token)
    {
        return AssertWriteAsync(client, address, "reset-password", csrf, HttpStatusCode.BadRequest, token,
            new { token = code, Credentials.Generate().Password }, "invalid_password_reset_token");
    }
}
