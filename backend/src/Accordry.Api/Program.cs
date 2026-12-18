using Accordry.Api;
using Accordry.Persistence;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Npgsql;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(20));
DatabaseSettings settings = builder.Configuration.GetRequiredSection("Database").Get<DatabaseSettings>()
    ?? throw new InvalidOperationException("Missing Database configuration.");
await using NpgsqlDataSource source = await settings.CreateDataSourceAsync("accordry_api", CancellationToken.None);
builder.Services.AddSingleton(source);
builder.Services.AddDbContext<AccordryDbContext>(options => options.UseNpgsql(source));
builder.Services.AddHealthChecks()
    .AddCheck<HostReadinessCheck>("host")
    .AddCheck<DatabaseReadinessCheck>("database", timeout: TimeSpan.FromMilliseconds(650));

WebApplication app = builder.Build();

var getOnly = new HttpMethodMetadata([HttpMethods.Get]);
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false })
    .WithMetadata(getOnly)
    .AllowAnonymous();
app.MapHealthChecks("/health/ready")
    .WithMetadata(getOnly)
    .AllowAnonymous();

await app.RunAsync();
