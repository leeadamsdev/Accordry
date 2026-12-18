using System.Net;
using System.Text.Json;
using Accordry.Persistence.Authentication;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Accordry.Persistence.IntegrationTests.Authentication.AuthHttp;

namespace Accordry.Persistence.IntegrationTests.Authentication;

public sealed class AuthenticationTests
{
    [Fact]
    public async Task RegistrationAcrossReplicasIsUniqueAndNeverConfirmsOrSignsInTheCaller()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        Credentials credentials = Credentials.Generate() with { Password = new string('a', 15) };
        Credentials duplicate = credentials with { Email = credentials.Email.ToUpperInvariant() };
        await AssertGetAsync(client, api.First, "me", HttpStatusCode.Unauthorized, token);
        await AssertWriteAsync(client, api.First, "register", null, HttpStatusCode.Forbidden, token, credentials);
        string csrf = await GetTokenAsync(client, api.First, token);
        await AssertInvalidInputsAsync(client, api.Second, csrf, credentials, token);

        await using AccordryDbContext db = postgres.CreateContext();
        Assert.False(await db.Users.AnyAsync(token));
        await Task.WhenAll(
            AssertWriteAsync(client, api.First, "register", csrf, HttpStatusCode.Accepted, token, credentials),
            AssertWriteAsync(client, api.Second, "register", csrf, HttpStatusCode.Accepted, token, duplicate));
        Account account = await db.Users.AsNoTracking().SingleAsync(token);
        Assert.False(string.IsNullOrEmpty(account.PasswordHash));
        Credentials replacement = duplicate with { Password = Credentials.Generate().Password };
        await AssertWriteAsync(client, api.First, "register", csrf, HttpStatusCode.Accepted, token, replacement);
        Account unchanged = await db.Users.AsNoTracking().SingleAsync(token);
        Assert.True(account.PasswordHash == unchanged.PasswordHash, "Duplicate registration changed the password.");
        Assert.False(account.EmailConfirmed);
        Assert.Equal(duplicate.Email, account.NormalizedEmail);
        AuthenticationEvent created = await db.Set<AuthenticationEvent>().SingleAsync(token);
        Assert.Equal("registration", created.Action);
        Assert.Equal(account.Id, created.AccountId);
        await AssertWriteAsync(client, api.Second, "login", csrf, HttpStatusCode.Unauthorized, token, credentials);
        await AssertGetAsync(client, api.First, "me", HttpStatusCode.Unauthorized, token);
        api.AssertLogsExclude(credentials.Email, credentials.Password, replacement.Password, csrf);
    }

    private static async Task AssertInvalidInputsAsync(HttpClient client, Uri address, string csrf,
        Credentials credentials, CancellationToken token)
    {
        object[] invalid = [
            credentials with { Email = "a@ " },
            credentials with { Email = "a b@example.test" },
            credentials with { Email = "a@exam ple.test" },
            credentials with { Email = "a\0@example.test" },
            new { email = (string?)null, credentials.Password },
            new { credentials.Email, password = (string?)null },
            new { credentials.Password },
            new { credentials.Email },
            new { credentials.Email, credentials.Password, emailConfirmed = true }
        ];
        foreach (object body in invalid)
        {
            await AssertWriteAsync(client, address, "register", csrf, HttpStatusCode.BadRequest, token, body);
            await AssertWriteAsync(client, address, "login", csrf, HttpStatusCode.BadRequest, token, body);
        }

        // A supplementary character occupies two UTF-16 code units but counts as one code point.
        string[] invalidPasswords = [new string('a', 13) + "\U0001F512", new string('a', 129), new string(' ', 15)];
        foreach (string password in invalidPasswords)
        {
            await AssertWriteAsync(client, address, "register", csrf, HttpStatusCode.BadRequest, token,
                credentials with { Password = password });
        }
    }

    [Fact]
    public async Task AuthenticationRequiresFreshAntiforgeryTokensAndLogoutInvalidatesReplayedCookies()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        Credentials credentials = await api.CreateAccountAsync();
        using HttpClient client = api.CreateClient();
        string anonymous = await GetTokenAsync(client, api.First, token);
        await AssertWriteAsync(client, api.Second, "login", null, HttpStatusCode.Forbidden, token, credentials);
        string cookie = await LoginAsync(client, api.Second, credentials, token);
        JsonElement me = await client.GetFromJsonAsync<JsonElement>(new Uri(api.First, "me"), token);
        Assert.Equal(credentials.Email, me.GetProperty("email").GetString());
        Assert.False(me.TryGetProperty("passwordHash", out _));
        Assert.False(me.TryGetProperty("securityStamp", out _));
        await AssertWriteAsync(client, api.First, "logout", anonymous, HttpStatusCode.Forbidden, token);
        await AssertWriteAsync(client, api.Second, "sessions", null, HttpStatusCode.Forbidden, token);
        string csrf = await GetTokenAsync(client, api.Second, token);
        await AssertWriteAsync(client, api.First, "logout", csrf, HttpStatusCode.NoContent, token);
        await AssertGetAsync(client, api.Second, "me", HttpStatusCode.Unauthorized, token);
        using HttpClient replay = api.CreateClient();
        replay.DefaultRequestHeaders.Add("Cookie", cookie);
        await AssertGetAsync(replay, api.Second, "me", HttpStatusCode.Unauthorized, token);
        api.AssertLogsExclude(credentials.Email, credentials.Password, csrf, anonymous, cookie.Split('=', 2)[1]);
        await using AccordryDbContext db = postgres.CreateContext();
        List<AuthenticationEvent> decisions = await db.Set<AuthenticationEvent>().ToListAsync(token);
        Assert.Equal(2, decisions.Count);
        Assert.Contains(decisions, decision => decision.Action == "login");
        Assert.Contains(decisions, decision => decision.Action == "logout");
        Assert.All(decisions, decision => Assert.Equal(me.GetProperty("id").GetString(), decision.AccountId?.ToString("N")));
    }

    [Fact]
    public async Task AccountDisablementAndCredentialChangesInvalidateExistingSessionsOnTheNextRequest()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        Credentials credentials = await api.CreateAccountAsync();
        using HttpClient client = api.CreateClient();
        await LoginAsync(client, api.First, credentials, token);
        await using AccordryDbContext db = postgres.CreateContext();
        Account account = await db.Users.SingleAsync(token);
        account.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync(token);
        await AssertGetAsync(client, api.Second, "me", HttpStatusCode.Unauthorized, token);

        await LoginAsync(client, api.Second, credentials, token);
        account.DisabledAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(token);
        await AssertGetAsync(client, api.First, "sessions", HttpStatusCode.Unauthorized, token);
        string csrf = await GetTokenAsync(client, api.Second, token);
        await AssertWriteAsync(client, api.First, "login", csrf, HttpStatusCode.Unauthorized, token, credentials);
    }

    [Fact]
    public async Task LoginFailuresAndAddressLimitsAreEnforcedAcrossReplicasDespiteForwardedHeaderSpoofing()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        using HttpClient client = api.CreateClient();
        Credentials valid = await api.CreateAccountAsync();
        Credentials wrong = valid with { Password = Credentials.Generate().Password };
        string csrf = await GetTokenAsync(client, api.First, token);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(index => AssertWriteAsync(client,
            index % 2 == 0 ? api.First : api.Second, "login", csrf, HttpStatusCode.Unauthorized, token, wrong)));
        await AssertWriteAsync(client, api.Second, "login", csrf, HttpStatusCode.TooManyRequests, token,
            valid with { Email = valid.Email.ToUpperInvariant() });

        // Use the cheaper registration route to test IP limits independently of the login budget.
        for (int i = 1; i <= 11; i++)
        {
            client.DefaultRequestHeaders.Remove("X-Forwarded-For");
            client.DefaultRequestHeaders.Add("X-Forwarded-For", $"192.0.2.{i}");
            HttpStatusCode expected = i == 11 ? HttpStatusCode.TooManyRequests : HttpStatusCode.Accepted;
            await AssertWriteAsync(client, i % 2 == 0 ? api.First : api.Second, "register", csrf, expected, token,
                Credentials.Generate());
        }
    }
}
