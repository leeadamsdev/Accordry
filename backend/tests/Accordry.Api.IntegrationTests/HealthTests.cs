using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Accordry.Api.IntegrationTests;

public sealed class HealthTests
{
    [Fact]
    public async Task ReadinessIsLimitedToTheRunningLifetime()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddHealthChecks().AddCheck<HostReadinessCheck>("host");
        using IHost host = builder.Build();
        HealthCheckService checks = host.Services.GetRequiredService<HealthCheckService>();

        Assert.Equal(HealthStatus.Unhealthy, (await checks.CheckHealthAsync(token)).Status);
        await host.StartAsync(token);
        Assert.Equal(HealthStatus.Healthy, (await checks.CheckHealthAsync(token)).Status);
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Equal(HealthStatus.Unhealthy, (await checks.CheckHealthAsync(token)).Status);
        await host.StopAsync(token);
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task HealthyHostRespondsWithoutCaching(string path)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await using var api = new ApiProcess();
        Uri address = await api.GetAddressAsync(timeout.Token);
        using HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });

        using HttpResponseMessage response = await GetHealthAsync(client, new Uri(address, path), timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(timeout.Token));
        Assert.True(response.Headers.CacheControl?.NoStore);

        using HttpResponseMessage post = await client.PostAsync(new Uri(address, path), null, timeout.Token);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }

    private static async Task<HttpResponseMessage> GetHealthAsync(HttpClient client, Uri uri, CancellationToken token)
    {
        // Kestrel can announce its address before the host raises ApplicationStarted.
        while (true)
        {
            HttpResponseMessage response = await client.GetAsync(uri, token);
            if (uri.AbsolutePath != "/health/ready" || response.StatusCode != HttpStatusCode.ServiceUnavailable)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(100), token);
        }
    }
}
