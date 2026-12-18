using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Accordry.Api;
using Accordry.Api.Http;
using Accordry.Api.Telemetry;
using Accordry.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(20));
builder.AddApiHttp();
builder.Services.AddApiContract();
builder.Services.AddHealthChecks()
    .AddCheck<HostReadinessCheck>("host")
    .AddCheck<DatabaseReadinessCheck>("database", timeout: TimeSpan.FromMilliseconds(650));

// The SDK starts the entry point for metadata only. A normal host always requires credentials.
bool generatingContract = Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";
using X509Certificate2? certificate = generatingContract ? null
    : KeyProtection.LoadCertificate(builder.Configuration["DataProtection:CertificatePath"]);
await using NpgsqlDataSource? source = generatingContract ? null : await CreateDataSourceAsync(builder.Configuration);
if (source is not null && certificate is not null)
{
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
app.MapHealthEndpoints();
if (app.Environment.IsDevelopment())
{
    // Let unknown documents fall through to the standard Problem Details response.
    app.MapOpenApi("/openapi/{documentName:regex(^v1$)}.json").ExcludeFromDescription();
}

await app.RunAsync();

static Task<NpgsqlDataSource> CreateDataSourceAsync(IConfiguration configuration)
{
    DatabaseSettings settings = configuration.GetRequiredSection("Database").Get<DatabaseSettings>()
        ?? throw new InvalidOperationException("Missing Database configuration.");
    return settings.CreateDataSourceAsync("accordry_api", CancellationToken.None);
}
