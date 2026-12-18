using System.Net;
using Accordry.Api.Health;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Accordry.Api.IntegrationTests.Health;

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
    [InlineData("/health/live", HttpStatusCode.OK, "Healthy")]
    [InlineData("/health/ready", HttpStatusCode.ServiceUnavailable, "Unhealthy")]
    public async Task UnavailableDependenciesAffectOnlyReadiness(string path, HttpStatusCode status, string body)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await using var api = new ApiProcess();
        Uri address = await api.GetAddressAsync(timeout.Token);
        using HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        client.DefaultRequestHeaders.Add("Origin", "https://untrusted.example");

        using HttpResponseMessage response = await client.GetAsync(new Uri(address, path), timeout.Token);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(body, await response.Content.ReadAsStringAsync(timeout.Token));
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));

        using HttpResponseMessage post = await client.PostAsync(new Uri(address, path), null, timeout.Token);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        Assert.Contains("GET", post.Content.Headers.Allow);
        Assert.Equal("application/problem+json", post.Content.Headers.ContentType?.MediaType);
    }
}
