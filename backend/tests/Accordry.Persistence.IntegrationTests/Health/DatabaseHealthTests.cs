using System.Net;
using Accordry.Api.IntegrationTests;
using Accordry.Migrator.DataProtection;
using Accordry.Migrator.Migrations;
using Accordry.Persistence.Authentication;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Health;

public sealed class DatabaseHealthTests
{
    [Fact]
    public async Task BothReplicasRequireMigrationAndPersistedKeysEvenAfterWarmup()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        ApiProcess.CreateTestCertificate(fixture.CertificatePath);
        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        Dictionary<string, string> settings = redis.ApiSettings(fixture.CertificatePath);
        await using var first = new ApiProcess(fixture.ApiConnectionString, settings);
        await using var second = new ApiProcess(fixture.ApiConnectionString, settings);
        Uri[] addresses = await Task.WhenAll(first.GetAddressAsync(token), second.GetAddressAsync(token));
        Assert.NotEqual(addresses[0], addresses[1]);

        using HttpClient client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        await Task.WhenAll(addresses.Select(uri => AssertReadinessAsync(client, uri, false, token)));

        await using AccordryDbContext db = fixture.CreateContext();
        var keys = KeyRingBootstrap.FromConfiguration(fixture.CertificatePath, null);
        await DatabaseMigration.ApplyAsync(db, keys, token);
        await Task.WhenAll(addresses.Select(uri => AssertReadinessAsync(client, uri, true, token)));

        db.Users.Add(new Account
        {
            UserName = "test",
            NormalizedUserName = "TEST",
            Email = "test@example.test",
            NormalizedEmail = "TEST@EXAMPLE.TEST"
        });
        await db.SaveChangesAsync(token);
        Assert.Equal(1, await db.DataProtectionKeys.ExecuteDeleteAsync(token));
        await Task.WhenAll(addresses.Select(uri => AssertReadinessAsync(client, uri, false, token)));
    }

    private static async Task AssertReadinessAsync(HttpClient client, Uri address, bool ready, CancellationToken token)
    {
        using HttpResponseMessage live = await client.GetAsync(new Uri(address, "/health/live"), token);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);

        using HttpResponseMessage response = await client.GetAsync(new Uri(address, "/health/ready"), token);
        Assert.Equal(ready ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(ready ? "Healthy" : "Unhealthy", await response.Content.ReadAsStringAsync(token));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }
}
