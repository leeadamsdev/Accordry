using System.Net;
using System.Text.Json;
using Xunit;

namespace Accordry.Api.IntegrationTests;

public sealed class StartupTests
{
    [Fact]
    public async Task DirectHttpCannotClaimToBeAnHttpsProxyOrObtainCookies()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        await using var api = new ApiProcess();
        Uri address = await api.GetAddressAsync(timeout.Token);
        using HttpClient client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.1");
        using HttpResponseMessage response = await client.GetAsync(new Uri(address, "/api/v1/auth/csrf"), timeout.Token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.True(response.Headers.CacheControl?.NoStore);
        using HttpResponseMessage protectedRoute = await client.GetAsync(new Uri(address, "/api/v1/auth/me"), timeout.Token);
        Assert.Equal(HttpStatusCode.Forbidden, protectedRoute.StatusCode);
        Assert.False(protectedRoute.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task ProductionDoesNotExposeSampleContentTestRoutesOrOpenApi()
    {
        using CancellationTokenSource timeout = CreateTimeout();
        await using var api = new ApiProcess();
        Uri address = await api.GetAddressAsync(timeout.Token);
        using HttpClient client = CreateClient();

        foreach (string path in new[] { "/", "/openapi/v1.json", "/api/v1/failure", "/api/v1/echo" })
        {
            using HttpResponseMessage response = await client.GetAsync(new Uri(address, path), timeout.Token);
            await AssertNotFoundAsync(response, timeout.Token);
        }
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
        await AssertNotFoundAsync(response, cancellationToken);
    }

    private static async Task AssertNotFoundAsync(HttpResponseMessage response, CancellationToken token)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.Contains("Server"));
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        Assert.Equal("not_found", document.RootElement.GetProperty("code").GetString());
        Assert.Equal(404, document.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(Assert.Single(response.Headers.GetValues("X-Trace-Id")), document.RootElement.GetProperty("traceId").GetString());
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
