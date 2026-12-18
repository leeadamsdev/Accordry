using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Accordry.Api;
using Accordry.Api.Authentication;
using Accordry.Api.Health;
using Accordry.Api.Http;
using Accordry.Api.Telemetry;
using Accordry.Persistence;
using Accordry.Persistence.DataProtection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using StackExchange.Redis;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(20));
builder.AddApiHttp();
builder.Services.AddApiContract();
builder.AddBrowserAuthentication();
builder.Services.AddHealthChecks()
    .AddCheck<HostReadinessCheck>("host")
    .AddCheck<DatabaseReadinessCheck>("database", timeout: TimeSpan.FromMilliseconds(650))
    .AddCheck<RedisReadinessCheck>("redis", timeout: TimeSpan.FromMilliseconds(650));

// The SDK starts the entry point for metadata only. A normal host always requires credentials.
bool generatingContract = Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";
using X509Certificate2? certificate = generatingContract ? null
    : KeyProtection.LoadCertificate(builder.Configuration["DataProtection:CertificatePath"]);
await using NpgsqlDataSource? source = generatingContract ? null : await CreateDataSourceAsync(builder.Configuration);
await using ConnectionMultiplexer? redis = generatingContract ? null : await RedisSettings.ConnectAsync(builder.Configuration);
if (generatingContract)
{
    builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
}
else if (source is not null && certificate is not null && redis is not null)
{
    builder.Services.AddSingleton(redis.GetDatabase());
    builder.Services.AddSingleton(source);
    builder.Services.AddDbContext<AccordryDbContext>(options => options.UseNpgsql(source));
    builder.Services.AddAccountIdentity();
    builder.Services.AddKeyProtection(certificate);
    builder.AddApiTelemetry();
}

WebApplication app = builder.Build();
app.UseRouting();
app.UseApiTelemetry();
app.UseApiHttp();
await app.UseBrowserAuthenticationAsync();
app.MapHealthEndpoints();
app.MapAuthentication();
if (app.Environment.IsDevelopment())
{
    // Let unknown documents fall through to the standard Problem Details response.
    app.MapOpenApi("/openapi/{documentName:regex(^v1$)}.json").AllowAnonymous().ExcludeFromDescription();
}

await app.RunAsync();

static Task<NpgsqlDataSource> CreateDataSourceAsync(IConfiguration configuration)
{
    DatabaseSettings settings = configuration.GetRequiredSection("Database").Get<DatabaseSettings>()
        ?? throw new InvalidOperationException("Missing Database configuration.");
    return settings.CreateDataSourceAsync("accordry_api", CancellationToken.None);
}
