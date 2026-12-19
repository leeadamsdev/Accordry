using Accordry.Persistence;
using Accordry.Persistence.Messaging;
using Accordry.Worker;
using Accordry.Worker.Email;
using Accordry.Worker.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;

HostApplicationBuilder builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders().AddJsonConsole(options =>
{
    options.TimestampFormat = "O";
    options.UseUtcTimestamp = true;
});
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(20));
DatabaseSettings database = builder.Configuration.GetRequiredSection("Database").Get<DatabaseSettings>()
    ?? throw new InvalidOperationException("Missing Database configuration.");
RabbitSettings broker = builder.Configuration.GetRequiredSection("RabbitMQ").Get<RabbitSettings>()
    ?? throw new InvalidOperationException("Missing RabbitMQ configuration.");
SmtpSettings smtp = builder.Configuration.GetRequiredSection("Smtp").Get<SmtpSettings>()
    ?? throw new InvalidOperationException("Missing SMTP configuration.");

using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
ConnectionFactory factory = await broker.CreateFactoryAsync(startup.Token);
SmtpSender sender = await smtp.CreateSenderAsync(startup.Token);
await using NpgsqlDataSource source = await database.CreateDataSourceAsync("accordry_worker", startup.Token, 10);
// Report dependency exceptions once at the worker boundary without logging commands or connection details.
builder.Services.AddDbContextFactory<AccordryDbContext>(options => options.UseNpgsql(source)
    .ConfigureWarnings(events => events.Ignore(RelationalEventId.CommandError, RelationalEventId.ConnectionError,
        CoreEventId.QueryIterationFailed)));
builder.Services.AddSingleton(broker);
builder.Services.AddSingleton(factory);
builder.Services.AddSingleton<DeliveryPublisher>();
builder.Services.AddSingleton<DeliveryConsumer>();
builder.Services.AddHostedService<DeliveryWorker>();
builder.Services.AddSingleton(sender);
builder.Services.AddSingleton(VerificationEmail.CreateKeyRing(new DirectoryInfo(smtp.KeyDirectory), readOnly: true));
builder.Services.AddHostedService<EmailWorker>();
builder.AddWorkerTelemetry();

IHost host = builder.Build();
await host.RunAsync();
