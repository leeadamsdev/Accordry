using System.Net;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.IntegrationTests.Messaging;
using Accordry.Persistence.Messaging;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using StackExchange.Redis;
using Xunit;
using static Accordry.Persistence.IntegrationTests.Authentication.AuthHttp;
using Session = Accordry.Api.Authentication.Session;

namespace Accordry.Persistence.IntegrationTests.Authentication;

public sealed class PasswordRecoveryTests
{
    [Fact]
    public async Task OnlyOneReplicaCanResetThePasswordAndAllPreviousSessionsOfThatAccountAreRevoked()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using RabbitMqFixture broker = await RabbitMqFixture.StartAsync(token);
        await using MailpitFixture inbox = await MailpitFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis, mailKeys: inbox.Keys, recoveryEnabled: true);
        await api.StartAsync(token, registrationEnabled: false);
        Credentials owner = await api.CreateAccountAsync();
        using HttpClient desktop = api.CreateClient();
        using HttpClient phone = api.CreateClient();
        using HttpClient other = api.CreateClient();
        using HttpClient anonymous = api.CreateClient();
        await LoginAsync(desktop, api.First, owner, token);
        await LoginAsync(phone, api.Second, owner, token);
        await LoginAsync(other, api.Second, await api.CreateAccountAsync(), token);
        string csrf = await GetTokenAsync(anonymous, api.Second, token);
        await AssertWriteAsync(anonymous, api.First, "register", csrf, HttpStatusCode.Forbidden, token, new { owner.Email });
        await AssertWriteAsync(anonymous, api.First, "forgot-password", csrf, HttpStatusCode.Accepted, token, new { owner.Email });
        await api.ReplaceFirstAsync(token, registrationEnabled: false);
        await using AccordryDbContext db = postgres.CreateContext();
        Account before = await db.Users.AsNoTracking().SingleAsync(user => user.Email == owner.Email, token);
        Assert.NotNull(before.SecurityStamp);
        RedisKey sessions = Session.KeyFor(before.Id, before.SecurityStamp);
        await using ConnectionMultiplexer connection = await redis.ConnectAsync();
        Assert.Equal(2, await connection.GetDatabase().HashLengthAsync(sessions).WaitAsync(token));

        string database = await postgres.GetWorkerConnectionStringAsync(token);
        await using var first = new WorkerProcess(database, broker, inbox);
        await using var second = new WorkerProcess(database, broker, inbox);
        await Task.WhenAll(first.WaitUntilReadyAsync(token), second.WaitUntilReadyAsync(token));
        PendingPasswordReset pending = await db.Set<PendingPasswordReset>().AsNoTracking().SingleAsync(token);
        await MailpitFixture.WaitForSubmissionAsync(db, pending.DeliveryId, token);
        string code = await inbox.ReadResetTokenAsync(pending.DeliveryId, owner.Email, token);
        Credentials updated = await RedeemOnceAsync(anonymous, api, csrf, code, owner, token);
        Assert.False(await connection.GetDatabase().KeyExistsAsync(sessions).WaitAsync(token));
        await AssertGetAsync(desktop, api.Second, "me", HttpStatusCode.Unauthorized, token);
        await AssertGetAsync(phone, api.First, "me", HttpStatusCode.Unauthorized, token);
        await AssertGetAsync(other, api.First, "me", HttpStatusCode.OK, token);
        await AssertGetAsync(anonymous, api.Second, "me", HttpStatusCode.Unauthorized, token);
        await AssertWriteAsync(anonymous, api.First, "login", csrf, HttpStatusCode.Unauthorized, token, owner);
        await LoginAsync(anonymous, api.Second, updated, token);
        await AssertCompletedAsync(db, inbox, before, token);
        api.AssertLogsExclude(owner.Email, owner.Password, updated.Password, code, csrf);
    }

    private static async Task<Credentials> RedeemOnceAsync(HttpClient client, AuthReplicas api, string csrf, string code,
        Credentials owner, CancellationToken token)
    {
        Credentials first = owner with { Password = new string('a', 14) + "\U0001F512" };
        Credentials second = owner with { Password = Credentials.Generate().Password };
        await AssertWriteAsync(client, api.First, "reset-password", null, HttpStatusCode.Forbidden, token,
            new { token = code, first.Password });
        await AssertWriteAsync(client, api.Second, "reset-password", csrf, HttpStatusCode.BadRequest, token,
            new { token = code, first.Password, owner.Email });
        foreach (string invalid in new[] { new string('a', 13) + "\U0001F512", new string('b', 129), new string(' ', 15) })
        {
            await AssertWriteAsync(client, api.First, "reset-password", csrf, HttpStatusCode.BadRequest, token,
                new { token = code, password = invalid }, "validation_failed");
        }

        HttpStatusCode[] statuses = await Task.WhenAll(RedeemAsync(api.First, first), RedeemAsync(api.Second, second));
        Assert.Contains(HttpStatusCode.NoContent, statuses);
        Assert.Contains(HttpStatusCode.BadRequest, statuses);
        await AssertWriteAsync(client, api.Second, "reset-password", csrf, HttpStatusCode.BadRequest, token,
            new { token = code, owner.Password }, "invalid_password_reset_token");
        api.AssertLogsExclude(first.Password, second.Password);
        return statuses[0] == HttpStatusCode.NoContent ? first : second;

        async Task<HttpStatusCode> RedeemAsync(Uri address, Credentials candidate)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "reset-password"));
            request.Headers.Add("X-CSRF-Token", csrf);
            request.Content = JsonContent.Create(new { token = code, candidate.Password });
            using HttpResponseMessage response = await client.SendAsync(request, token);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.False(response.Headers.Contains("Set-Cookie"));
            return response.StatusCode;
        }
    }

    private static async Task AssertCompletedAsync(AccordryDbContext db, MailpitFixture inbox, Account before,
        CancellationToken token)
    {
        Assert.False(await db.Set<PendingPasswordReset>().AnyAsync(token));
        Account after = await db.Users.AsNoTracking().SingleAsync(user => user.Id == before.Id, token);
        Assert.NotNull(after.SecurityStamp);
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        AuthenticationEvent audit = await db.Set<AuthenticationEvent>().SingleAsync(
            item => item.Action == "password_reset" && item.Outcome == "completed", token);
        Assert.Equal(before.Id, audit.AccountId);
        OutboxEntry entry = await db.Set<OutboxEntry>().SingleAsync(item => item.EmailKind == EmailKind.PasswordChanged, token);
        DateTimeOffset expectedExpiry = audit.OccurredAt.AddDays(1);
        Assert.InRange(entry.ExpiresAt, expectedExpiry, expectedExpiry.AddSeconds(1));
        await MailpitFixture.WaitForSubmissionAsync(db, entry.Id, token);
        using MimeMessage notice = await inbox.ReadMessageAsync("Your Accordry password has been reset", 2, token);
        Assert.Equal(before.Email, Assert.Single(notice.To.Mailboxes).Address);
        Assert.Equal($"{entry.Id:N}@accordry.test", notice.MessageId);
        Assert.Contains("previous sessions", notice.TextBody, StringComparison.Ordinal);
        Assert.Contains("previous sessions", notice.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("token", notice.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("token", notice.HtmlBody, StringComparison.Ordinal);
        Assert.False(await db.Set<OutboxEntry>().AnyAsync(item => item.ProtectedEmail != null, token));
    }
}
