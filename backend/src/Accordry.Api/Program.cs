using Accordry.Api;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(20));
builder.Services.AddHealthChecks().AddCheck<HostReadinessCheck>("host");

WebApplication app = builder.Build();

var getOnly = new HttpMethodMetadata([HttpMethods.Get]);
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false })
    .WithMetadata(getOnly)
    .AllowAnonymous();
app.MapHealthChecks("/health/ready")
    .WithMetadata(getOnly)
    .AllowAnonymous();

await app.RunAsync();
