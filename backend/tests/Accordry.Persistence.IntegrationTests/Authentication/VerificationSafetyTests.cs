using System.Net;
using System.Text.Json;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.Messaging;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Accordry.Persistence.IntegrationTests.Authentication.AuthHttp;

namespace Accordry.Persistence.IntegrationTests.Authentication;

public sealed class VerificationSafetyTests
{
    [Fact]
    public async Task ResendReplacesTheLinkAndWorkersDiscardTheEarlierQueuedMessage()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        var credentials = Credentials.Generate();
        var input = new { credentials.Email };
        string csrf = await GetTokenAsync(client, api.First, token);
        await AssertWriteAsync(client, api.First, "register", csrf, HttpStatusCode.Accepted, token, input);

        await using AccordryDbContext db = postgres.CreateContext();
        DbSet<PendingVerification> pending = db.Set<PendingVerification>();
        Guid original = await pending.Select(item => item.DeliveryId).SingleAsync(token);
        string first = await ReadTokenAsync(db, api, original, token);
        var broker = new DeliveryOutbox(db);
        Assert.NotNull(await broker.ClaimAsync(token));
        Assert.Equal(ReceiptResult.Ready, await broker.AcceptAsync(original, token));

        await pending.ExecuteUpdateAsync(update => update.SetProperty(item => item.RequestedAt, DateTimeOffset.UtcNow.AddMinutes(-2)), token);
        await AssertWriteAsync(client, api.Second, "resend-verification", csrf, HttpStatusCode.Accepted, token, input);
        Guid replacement = await pending.Select(item => item.DeliveryId).SingleAsync(token);
        Assert.NotEqual(original, replacement);
        Assert.Null(await new EmailOutbox(db).ClaimAsync(token));
        Assert.Equal(EmailState.Superseded, (await broker.FindAsync(original, token))?.EmailState);
        Assert.Null(await db.Set<OutboxEntry>().Where(item => item.Id == original).Select(item => item.ProtectedEmail).SingleAsync(token));
        await AssertInvalidAsync(client, api.First, csrf, first, credentials.Password, token);
        Assert.False((await db.Users.AsNoTracking().SingleAsync(token)).EmailConfirmed);

        string fresh = await ReadTokenAsync(db, api, replacement, token);
        await AssertWriteAsync(client, api.Second, "verify-email", csrf, HttpStatusCode.NoContent, token,
            new { token = fresh, credentials.Password });
        Assert.True((await db.Users.AsNoTracking().SingleAsync(token)).EmailConfirmed);
        Assert.False(await pending.AnyAsync(token));
        List<AuthenticationEvent> events = await db.Set<AuthenticationEvent>().ToListAsync(token);
        Assert.Single(events, item => item.Action == "verify_email" && item.Outcome == "confirmed");
        Assert.Single(events, item => item.Action == "resend_verification" && item.Outcome == "queued");
        api.AssertLogsExclude(first, fresh, credentials.Password, credentials.Email);
    }

    [Fact]
    public async Task ExpiredTamperedDisabledOrChangedCredentialsCannotActivateAnAccount()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        string csrf = await GetTokenAsync(client, api.First, token);
        var credentials = Credentials.Generate();
        await AssertWriteAsync(client, api.First, "register", csrf, HttpStatusCode.Accepted, token, new { credentials.Email });
        await using AccordryDbContext db = postgres.CreateContext();
        PendingVerification pending = await db.Set<PendingVerification>().AsNoTracking().SingleAsync(token);
        string link = await ReadTokenAsync(db, api, pending.DeliveryId, token);
        string altered = (link[0] == 'a' ? "b" : "a") + link[1..];
        await AssertInvalidAsync(client, api.Second, csrf, altered, credentials.Password, token);
        await AssertInvalidAsync(client, api.First, csrf, "invalid", credentials.Password, token);
        Account account = await db.Users.SingleAsync(token);
        account.DisabledAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(token);
        await AssertInvalidAsync(client, api.Second, csrf, link, credentials.Password, token);
        account.DisabledAt = null;
        account.Email = Credentials.Generate().Email;
        await db.SaveChangesAsync(token);
        await AssertInvalidAsync(client, api.First, csrf, link, credentials.Password, token);
        account.Email = credentials.Email;
        string? stamp = account.SecurityStamp;
        account.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync(token);
        await AssertInvalidAsync(client, api.First, csrf, link, credentials.Password, token);
        account.SecurityStamp = stamp;
        await db.SaveChangesAsync(token);
        await db.Set<PendingVerification>().ExecuteUpdateAsync(update =>
            update.SetProperty(item => item.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)), token);
        await AssertInvalidAsync(client, api.Second, csrf, link, credentials.Password, token);
        Account unchanged = await db.Users.AsNoTracking().SingleAsync(token);
        Assert.False(unchanged.EmailConfirmed);
        Assert.Null(unchanged.PasswordHash);
        Assert.False(await db.Set<AuthenticationEvent>().AnyAsync(item => item.Action == "verify_email", token));
        api.AssertLogsExclude(link, altered, credentials.Password);
    }

    [Fact]
    public async Task FailureToPersistTheChallengeRollsBackAccountAuditAndDelivery()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        string csrf = await GetTokenAsync(client, api.First, token);
        // Simulate a deployment with the outbox but without the new table on this disposable database.
        await using var db = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(postgres.MigratorConnectionString).Options);
        await db.Database.MigrateAsync("20261219132544_VerificationEmailDelivery", token);
        var credentials = Credentials.Generate();
        await AssertWriteAsync(client, api.Second, "register", csrf, HttpStatusCode.ServiceUnavailable, token, new { credentials.Email });
        Assert.False(await db.Users.AnyAsync(token));
        Assert.False(await db.Set<AuthenticationEvent>().AnyAsync(token));
        Assert.False(await db.Set<OutboxEntry>().AnyAsync(token));
        api.AssertLogsExclude(credentials.Email);
    }

    private static async Task<string> ReadTokenAsync(AccordryDbContext db, AuthReplicas api, Guid id, CancellationToken token)
    {
        byte[]? payload = await db.Set<OutboxEntry>().Where(item => item.Id == id).Select(item => item.ProtectedEmail).SingleAsync(token);
        Assert.NotNull(payload);
        var email = AccountEmail.Open(AccountEmail.CreateKeyRing(api.MailKeys, readOnly: true),
            id, payload, EmailKind.Verification);
        Assert.NotNull(email.Token);
        return email.Token;
    }

    private static async Task AssertInvalidAsync(HttpClient client, Uri address, string csrf, string code, string password,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "verify-email"));
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Content = JsonContent.Create(new { token = code, password });
        using HttpResponseMessage response = await client.SendAsync(request, token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("invalid_verification_token", body.GetProperty("code").GetString());
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }
}
