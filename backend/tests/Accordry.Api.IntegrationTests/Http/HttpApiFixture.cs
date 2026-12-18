using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using Accordry.Api.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Validation;
using Xunit;

namespace Accordry.Api.IntegrationTests.Http;

public sealed class HttpApiFixture : IAsyncLifetime
{
    private readonly WebApplication _app;

    public HttpApiFixture()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Configuration["Http:RequestTimeoutSeconds"] = "1";
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.AddApiHttp();
        // Validation metadata is generated in the assembly that declares the request type.
        builder.Services.AddValidation();

        _app = builder.Build();
        _app.UseRouting();
        _app.UseApiHttp();
        RouteGroupBuilder group = _app.MapGroup("/api/v1");
        group.MapPost("/echo", (EchoRequest request) => TypedResults.Ok(request));
        group.MapGet("/status/{status:int}", (int status) => TypedResults.StatusCode(status));
        group.MapGet("/failure", IResult () => throw new InvalidOperationException("fixture-private"));
        group.MapGet("/dependency", IResult () => throw new TimeoutException("fixture-private"));
        group.MapGet("/wait", (CancellationToken token) => Task.Delay(Timeout.Infinite, token));
    }

    public HttpClient Client { get; } = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public async ValueTask InitializeAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await _app.StartAsync(timeout.Token);
        Client.BaseAddress = new Uri(_app.Urls.Single() + "/api/v1/");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }
}

[ValidatableType]
internal sealed class EchoRequest
{
    [Required]
    public string? DisplayName { get; init; }

    [Range(1, 100)]
    public int Count { get; init; } = 1;

    public ReviewState State { get; init; }
    public JsonElement? Payload { get; init; }
}

internal enum ReviewState
{
    Draft,
    ReadyForReview
}
