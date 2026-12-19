using System.Net;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.IntegrationTests.Messaging;
using Accordry.Persistence.Messaging;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;
using static Accordry.Persistence.IntegrationTests.Authentication.AuthHttp;

namespace Accordry.Persistence.IntegrationTests.Authentication;

public sealed class EmailVerificationTests
{
    [Fact]
    public async Task RegistrationSurvivesReplicaReplacementAndOnlyOneReplicaCanRedeemTheDeliveredLink()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using RabbitMqFixture broker = await RabbitMqFixture.StartAsync(token);
        await using MailpitFixture inbox = await MailpitFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis, mailKeys: inbox.Keys);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        Credentials credentials = Credentials.Generate() with { Password = new string('a', 14) + "\U0001F512" };
        var registration = new { credentials.Email };
        string csrf = await GetTokenAsync(client, api.First, token);
        await AssertWriteAsync(client, api.First, "register", csrf, HttpStatusCode.Accepted, token, registration);
        await AssertWriteAsync(client, api.Second, "register", csrf, HttpStatusCode.Accepted, token, registration);
        await AssertWriteAsync(client, api.Second, "login", csrf, HttpStatusCode.Unauthorized, token, credentials);
        await AssertResendAcceptedAsync(client, api.Second, csrf, credentials.Email, token);

        // No workers have started. The issuing API can disappear before publication.
        await api.ReplaceFirstAsync(token);
        await using AccordryDbContext db = postgres.CreateContext();
        PendingVerification pending = await db.Set<PendingVerification>().SingleAsync(token);
        Assert.Equal(pending.DeliveryId, (await db.Set<OutboxEntry>().SingleAsync(token)).Id);
        string database = await postgres.GetWorkerConnectionStringAsync(token);
        await using var first = new WorkerProcess(database, broker, inbox);
        await using var second = new WorkerProcess(database, broker, inbox);
        await Task.WhenAll(first.WaitUntilReadyAsync(token), second.WaitUntilReadyAsync(token));
        await WaitForSubmissionAsync(db, pending.DeliveryId, token);
        string code = await inbox.ReadVerificationTokenAsync(pending.DeliveryId, credentials.Email, token);
        await AssertSingleRedemptionAsync(client, api, csrf, code, credentials.Password, token);
        Assert.False(await db.Set<PendingVerification>().AnyAsync(token));
        await AssertGetAsync(client, api.First, "me", HttpStatusCode.Unauthorized, token);
        await LoginAsync(client, api.Second, credentials, token);
        await AssertGetAsync(client, api.First, "me", HttpStatusCode.OK, token);
        api.AssertLogsExclude(credentials.Email, credentials.Password, csrf, code);
    }

    private static async Task WaitForSubmissionAsync(AccordryDbContext db, Guid id, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var outbox = new DeliveryOutbox(db);
        while (true)
        {
            DeliveryStatus? status = await outbox.FindAsync(id, timeout.Token);
            Assert.NotNull(status);
            Assert.NotEqual(DeliveryState.Failed, status.State);
            if (status.EmailState is not (EmailState.Queued or EmailState.Sending))
            {
                Assert.Equal(EmailState.Accepted, status.EmailState);
                Assert.Equal(1, status.EmailAttempts);
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
    }

    private static async Task AssertSingleRedemptionAsync(HttpClient client, AuthReplicas api, string csrf,
        string code, string password, CancellationToken token)
    {
        var request = new { token = code, password };
        await AssertWriteAsync(client, api.First, "verify-email", null, HttpStatusCode.Forbidden, token, request);
        await AssertWriteAsync(client, api.Second, "verify-email", csrf, HttpStatusCode.BadRequest, token,
            new { token = code, password, emailConfirmed = true });
        await AssertWriteAsync(client, api.First, "verify-email", csrf, HttpStatusCode.BadRequest, token,
            new { token = code });

        // A supplementary character occupies two UTF-16 code units but counts as one scalar.
        string?[] invalid = [
            null, new string('a', 13) + "\U0001F512", new string('a', 129), new string(' ', 15), new string('a', 257)
        ];
        foreach (string? candidate in invalid)
        {
            await AssertWriteAsync(client, api.Second, "verify-email", csrf, HttpStatusCode.BadRequest, token,
                new { token = code, password = candidate });
        }

        HttpStatusCode[] results = await Task.WhenAll(RedeemAsync(api.First), RedeemAsync(api.Second));
        Assert.Contains(HttpStatusCode.NoContent, results);
        Assert.Contains(HttpStatusCode.BadRequest, results);
        await AssertWriteAsync(client, api.Second, "verify-email", csrf, HttpStatusCode.BadRequest, token,
            new { token = code, Credentials.Generate().Password });

        async Task<HttpStatusCode> RedeemAsync(Uri address)
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "verify-email"));
            post.Headers.Add("X-CSRF-Token", csrf);
            post.Content = JsonContent.Create(request);
            using HttpResponseMessage response = await client.SendAsync(post, token);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.False(response.Headers.Contains("Set-Cookie"));
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task ResendHidesAccountStatusAndSharesOneAddressBudgetAcrossReplicas()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        string csrf = await GetTokenAsync(client, api.First, token);
        Credentials pending = await api.CreateAccountAsync(confirmed: false);
        Credentials confirmed = await api.CreateAccountAsync();
        Credentials disabled = await api.CreateAccountAsync(confirmed: false);
        await using AccordryDbContext db = postgres.CreateContext();
        Account blocked = await db.Users.SingleAsync(account => account.Email == disabled.Email, token);
        blocked.DisabledAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(token);

        await AssertWriteAsync(client, api.Second, "resend-verification", null, HttpStatusCode.Forbidden, token,
            new { pending.Email });
        await AssertWriteAsync(client, api.First, "resend-verification", csrf, HttpStatusCode.BadRequest, token, pending);
        await AssertResendAcceptedAsync(client, api.First, csrf, Credentials.Generate().Email, token);
        await AssertResendAcceptedAsync(client, api.Second, csrf, confirmed.Email, token);
        await AssertResendAcceptedAsync(client, api.First, csrf, disabled.Email, token);
        Assert.False(await db.Set<OutboxEntry>().AnyAsync(token));

        await AssertResendAcceptedAsync(client, api.Second, csrf, pending.Email.ToUpperInvariant(), token);
        await AssertWriteAsync(client, api.First, "resend-verification", csrf, HttpStatusCode.TooManyRequests, token,
            new { pending.Email });
        OutboxEntry queued = await db.Set<OutboxEntry>().SingleAsync(token);
        Assert.Equal(EmailState.Queued, queued.EmailState);
        byte[] payload = Assert.IsType<byte[]>(queued.ProtectedEmail);
        var message = VerificationEmail.Open(VerificationEmail.CreateKeyRing(api.MailKeys, readOnly: true),
            queued.Id, payload);
        Assert.Equal(pending.Email, message.Recipient);
        api.AssertLogsExclude(pending.Email, confirmed.Email, disabled.Email, message.Token, csrf);
    }

    [Fact]
    public async Task RejectedLegacyLoginPreservesTheIssuedLinkEvenAfterRegistrationCloses()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        string csrf = await GetTokenAsync(client, api.First, token);
        Credentials pending = await api.CreateAccountAsync(confirmed: false);
        await using AccordryDbContext db = postgres.CreateContext();
        Account legacy = await db.Users.SingleAsync(token);
        var options = new PasswordHasherOptions();
        options.IterationCount /= 2;
        legacy.PasswordHash = new PasswordHasher<Account>(Options.Create(options)).HashPassword(legacy, pending.Password);
        await db.SaveChangesAsync(token);
        await AssertResendAcceptedAsync(client, api.Second, csrf, pending.Email, token);
        OutboxEntry queued = await db.Set<OutboxEntry>().SingleAsync(token);
        var message = VerificationEmail.Open(VerificationEmail.CreateKeyRing(api.MailKeys, readOnly: true),
            queued.Id, Assert.IsType<byte[]>(queued.ProtectedEmail));

        // An unconfirmed legacy password must remain unusable even after the owner verifies the address.
        await AssertWriteAsync(client, api.Second, "login", csrf, HttpStatusCode.Unauthorized, token, pending);
        Assert.Equal(legacy.SecurityStamp, (await db.Users.AsNoTracking().SingleAsync(token)).SecurityStamp);
        await api.ReplaceFirstAsync(token, registrationEnabled: false);
        await AssertWriteAsync(client, api.First, "resend-verification", csrf, HttpStatusCode.Forbidden, token,
            new { pending.Email });
        Credentials owner = pending with { Password = string.Concat(Enumerable.Repeat("\U0001F512", 128)) };
        await AssertWriteAsync(client, api.First, "verify-email", csrf, HttpStatusCode.NoContent, token,
            new { message.Token, owner.Password });
        await AssertGetAsync(client, api.Second, "me", HttpStatusCode.Unauthorized, token);
        await AssertWriteAsync(client, api.First, "login", csrf, HttpStatusCode.Unauthorized, token, pending);
        await LoginAsync(client, api.Second, owner, token);
        api.AssertLogsExclude(pending.Email, pending.Password, owner.Password, message.Token, csrf);
    }

    private static async Task AssertResendAcceptedAsync(HttpClient client, Uri address, string csrf,
        string email, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "resend-verification"));
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Content = JsonContent.Create(new { email });
        using HttpResponseMessage response = await client.SendAsync(request, token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Null(response.Headers.Location);
        Assert.Empty(await response.Content.ReadAsStringAsync(token));
    }
}
