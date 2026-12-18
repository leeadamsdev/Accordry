using System.Net;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Health;

internal static class Readiness
{
    public static async Task AssertAsync(HttpClient client, Uri address, bool ready, CancellationToken token)
    {
        var endpoint = new Uri(address, "/health/ready");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        // Cold database and key-ring initialisation can outlast one probe after recovery.
        // An outage must be visible immediately. Only retry a valid unhealthy response.
        while (true)
        {
            using (HttpResponseMessage response = await client.GetAsync(endpoint, timeout.Token))
            {
                Assert.True(response.Headers.CacheControl?.NoStore);
                string body = await response.Content.ReadAsStringAsync(timeout.Token);
                if (!ready || response.StatusCode != HttpStatusCode.ServiceUnavailable)
                {
                    Assert.Equal(ready ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, response.StatusCode);
                    Assert.Equal(ready ? "Healthy" : "Unhealthy", body);
                    return;
                }

                Assert.Equal("Unhealthy", body);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);
        }
    }
}
