using System.Net;
using Accordry.Api.IntegrationTests;
using Xunit;

namespace Accordry.Persistence.IntegrationTests;

public sealed class DatabaseHealthTests
{
    [Fact]
    public async Task BothReplicasBecomeReadyOnlyAfterMigration()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await using var first = new ApiProcess(fixture.ApiConnectionString);
        await using var second = new ApiProcess(fixture.ApiConnectionString);
        Uri[] addresses = await Task.WhenAll(first.GetAddressAsync(token), second.GetAddressAsync(token));
        Assert.NotEqual(addresses[0], addresses[1]);

        using HttpClient client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        await Task.WhenAll(addresses.Select(uri => AssertReadinessAsync(client, uri, false, token)));

        await using AccordryDbContext db = fixture.CreateContext();
        await DatabaseMigration.ApplyAsync(db, token);
        await Task.WhenAll(addresses.Select(uri => AssertReadinessAsync(client, uri, true, token)));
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
