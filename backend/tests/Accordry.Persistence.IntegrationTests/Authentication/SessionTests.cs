using System.Net;
using System.Text.Json;
using Xunit;
using static Accordry.Persistence.IntegrationTests.Authentication.AuthHttp;

namespace Accordry.Persistence.IntegrationTests.Authentication;

public sealed class SessionTests
{
    [Fact]
    public async Task SigningInAgainInvalidatesThePreviousCookieEvenWhenSwitchingAccounts()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        using HttpClient browser = api.CreateClient();
        string original = await LoginAsync(browser, api.First, await api.CreateAccountAsync(), token);
        await LoginAsync(browser, api.Second, await api.CreateAccountAsync(), token);
        using HttpClient replay = api.CreateClient();
        replay.DefaultRequestHeaders.Add("Cookie", original);
        await AssertGetAsync(replay, api.First, "me", HttpStatusCode.Unauthorized, token);
        await AssertGetAsync(browser, api.First, "me", HttpStatusCode.OK, token);
    }

    [Fact]
    public async Task SessionOwnershipIsEnforcedAndConcurrentRequestsCannotResurrectRevokedSessions()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        Credentials owner = await api.CreateAccountAsync();
        using HttpClient desktop = api.CreateClient();
        using HttpClient phone = api.CreateClient();
        using HttpClient other = api.CreateClient();
        await LoginAsync(desktop, api.First, owner, token);
        await LoginAsync(phone, api.Second, owner, token);
        await LoginAsync(other, api.First, await api.CreateAccountAsync(), token);
        JsonElement[] sessions = await SessionsAsync(desktop, api.Second, token);
        Assert.Equal(2, sessions.Length);
        JsonElement remote = Assert.Single(sessions, item => !item.GetProperty("current").GetBoolean());
        Assert.True(remote.GetProperty("createdAt").GetDateTime() <= remote.GetProperty("lastSeenAt").GetDateTime());
        Assert.True(remote.GetProperty("lastSeenAt").GetDateTime() < remote.GetProperty("expiresAt").GetDateTime());
        string route = $"sessions/{remote.GetProperty("id").GetString()}";

        string otherToken = await GetTokenAsync(other, api.Second, token);
        await AssertWriteAsync(other, api.First, route, otherToken, HttpStatusCode.NotFound, token);
        await AssertGetAsync(phone, api.First, "me", HttpStatusCode.OK, token);

        string csrf = await GetTokenAsync(desktop, api.Second, token);
        Task[] competing = [.. Enumerable.Range(0, 8).Select(_ => ReadDuringRevocationAsync(phone, api.Second, token))];
        await Task.WhenAll(competing.Append(AssertWriteAsync(desktop, api.First, route, csrf, HttpStatusCode.NoContent, token)));
        await AssertGetAsync(phone, api.First, "me", HttpStatusCode.Unauthorized, token);
        await AssertGetAsync(phone, api.Second, "me", HttpStatusCode.Unauthorized, token);
        Assert.Single(await SessionsAsync(desktop, api.First, token));
        await LoginAsync(phone, api.First, owner, token);
        await AssertWriteAsync(desktop, api.Second, "sessions", csrf, HttpStatusCode.NoContent, token);
        await AssertGetAsync(desktop, api.First, "me", HttpStatusCode.Unauthorized, token);
        await AssertGetAsync(phone, api.Second, "me", HttpStatusCode.Unauthorized, token);
        await AssertGetAsync(other, api.Second, "me", HttpStatusCode.OK, token);
    }

    [Fact]
    public async Task EleventhSessionEvictsTheOldestAcrossReplicas()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        Credentials owner = await api.CreateAccountAsync();
        using HttpClient original = api.CreateClient();
        await LoginAsync(original, api.First, owner, token);
        for (int i = 0; i < 9; i++)
        {
            using HttpClient additional = api.CreateClient();
            await LoginAsync(additional, i % 2 == 0 ? api.First : api.Second, owner, token);
        }

        Assert.Equal(10, (await SessionsAsync(original, api.Second, token)).Length);
        using HttpClient latest = api.CreateClient();
        await LoginAsync(latest, api.Second, owner, token);
        Assert.Equal(10, (await SessionsAsync(latest, api.First, token)).Length);
        await AssertGetAsync(original, api.Second, "me", HttpStatusCode.Unauthorized, token);
    }

    [Fact]
    public async Task ActivityExtendsIdleExpiryButCannotExtendAbsoluteLifetime()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis, idleSeconds: 3, lifetimeSeconds: 6);
        await api.StartAsync(token);
        Credentials owner = await api.CreateAccountAsync();
        using HttpClient idle = api.CreateClient();
        using HttpClient active = api.CreateClient();
        await LoginAsync(idle, api.First, owner, token);
        JsonElement session = Assert.Single(await SessionsAsync(idle, api.First, token));
        await LoginAsync(active, api.Second, owner, token);
        string csrf = await GetTokenAsync(active, api.Second, token);
        for (int i = 0; i < 4; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            await AssertGetAsync(active, i % 2 == 0 ? api.First : api.Second, "me", HttpStatusCode.OK, token);
        }

        // A list request would prune expired sessions and mask a stale entry during revocation.
        string expired = $"sessions/{session.GetProperty("id").GetString()}";
        await AssertWriteAsync(active, api.First, expired, csrf, HttpStatusCode.NotFound, token);
        await AssertGetAsync(idle, api.Second, "me", HttpStatusCode.Unauthorized, token);
        Assert.Single(await SessionsAsync(active, api.First, token));
        await Task.Delay(TimeSpan.FromMilliseconds(2200), token);
        await AssertGetAsync(active, api.Second, "me", HttpStatusCode.Unauthorized, token);
    }

    [Fact]
    public async Task SessionsSurviveReplicaReplacementButFailClosedDuringRedisOutageAndExpireOnRedisRestart()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        CancellationToken token = timeout.Token;
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        await using var api = new AuthReplicas(postgres, redis);
        await api.StartAsync(token);
        Credentials owner = await api.CreateAccountAsync();
        using HttpClient client = api.CreateClient();
        string cookie = await LoginAsync(client, api.First, owner, token);
        await api.ReplaceFirstAsync(token);
        await AssertGetAsync(client, api.First, "me", HttpStatusCode.OK, token);
        await AssertGetAsync(client, api.Second, "me", HttpStatusCode.OK, token);

        using HttpClient anonymous = api.CreateClient();
        string csrf = await GetTokenAsync(anonymous, api.Second, token);
        await redis.Container.StopAsync(token);
        await AssertGetAsync(client, api.First, "/health/live", HttpStatusCode.OK, token);
        await AssertGetAsync(client, api.Second, "/health/ready", HttpStatusCode.ServiceUnavailable, token);
        await AssertGetAsync(client, api.First, "me", HttpStatusCode.ServiceUnavailable, token);
        await AssertWriteAsync(anonymous, api.Second, "login", csrf, HttpStatusCode.ServiceUnavailable, token, owner);
        await redis.Container.StartAsync(token);
        // Docker may allocate a different loopback port after a container restart.
        await api.ReplaceFirstAsync(token);
        await AssertGetAsync(client, api.First, "/health/ready", HttpStatusCode.OK, token);
        using HttpClient replay = api.CreateClient();
        replay.DefaultRequestHeaders.Add("Cookie", cookie);
        await AssertGetAsync(replay, api.First, "me", HttpStatusCode.Unauthorized, token);
        await LoginAsync(client, api.First, owner, token);
        await AssertGetAsync(client, api.First, "me", HttpStatusCode.OK, token);

        await postgres.StopAsync(token);
        await AssertGetAsync(client, api.First, "/health/live", HttpStatusCode.OK, token);
        await AssertGetAsync(client, api.First, "me", HttpStatusCode.ServiceUnavailable, token);
    }

    private static async Task ReadDuringRevocationAsync(HttpClient client, Uri address, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync(new Uri(address, "me"), token);
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized);
    }
}
