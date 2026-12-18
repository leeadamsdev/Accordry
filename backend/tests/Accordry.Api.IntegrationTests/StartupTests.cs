using System.Net;
using Xunit;

namespace Accordry.Api.IntegrationTests;

public sealed class StartupTests
{
    [Fact]
    public async Task EmptyHostReturnsNotFoundWithoutSampleContent()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        await using var api = new ApiProcess();
        Uri address = await api.GetAddressAsync(timeout.Token);
        using HttpClient client = CreateClient();

        using HttpResponseMessage response = await client.GetAsync(address, timeout.Token);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(timeout.Token));
    }

    [Fact]
    public async Task OneInstanceKeepsServingWhenTheOtherIsTerminated()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        using HttpClient client = CreateClient();
        await using var survivor = new ApiProcess();
        Uri address = await survivor.GetAddressAsync(timeout.Token);

        await using (var other = new ApiProcess())
        {
            Uri otherAddress = await other.GetAddressAsync(timeout.Token);
            Assert.NotEqual(address, otherAddress);
            await Task.WhenAll(
                CheckHostAsync(client, address, timeout.Token),
                CheckHostAsync(client, otherAddress, timeout.Token));
        }

        await CheckHostAsync(client, address, timeout.Token);
    }

    private static async Task CheckHostAsync(HttpClient client, Uri address, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.GetAsync(new Uri(address, "/unmapped"), cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static HttpClient CreateClient()
    {
        return new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
    }

    private static CancellationTokenSource CreateTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return timeout;
    }
}
