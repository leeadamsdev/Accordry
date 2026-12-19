using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Accordry.Migrator.DataProtection;
using Accordry.Migrator.Messaging;
using Accordry.Migrator.Migrations;
using Accordry.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

using var shutdown = new CancellationTokenSource();
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
using var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Cancel);
using PosixSignalRegistration? terminate = OperatingSystem.IsWindows()
    ? null
    : PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);

void Cancel(PosixSignalContext signal)
{
    signal.Cancel = true;
    shutdown.Cancel();
}

try
{
    IConfiguration configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    int seconds = configuration.GetValue("MigrationTimeoutSeconds", 120);
    if (seconds is < 1 or > 1800)
    {
        throw new InvalidOperationException("Invalid migration time limit.");
    }

    timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
    return await RunAsync(args, configuration, seconds, timeout.Token);
}
catch (Exception exception) when (exception.GetBaseException() is TimeoutException or OperationCanceledException)
{
    Console.Error.WriteLine(shutdown.IsCancellationRequested
        ? "Database operation cancelled."
        : "Database operation timed out.");
    return 1;
}
catch (KeyRingConfigurationException exception)
{
    Console.Error.WriteLine($"Migration failed. {exception.Message}");
    return 1;
}
catch (CryptographicException)
{
    Console.Error.WriteLine("Migration failed during cryptographic processing. Check the Data Protection certificate and key ring.");
    return 1;
}
catch (Exception exception)
{
    // Database exceptions may contain sensitive server or connection details.
    Console.Error.WriteLine($"Database operation failed ({exception.GetType().Name}, SQLSTATE {(exception as PostgresException)?.SqlState ?? "unavailable"}).");
    return 1;
}

static async Task<int> RunAsync(string[] args, IConfiguration configuration, int timeoutSeconds, CancellationToken token)
{
    DatabaseSettings settings = configuration.GetRequiredSection("Database").Get<DatabaseSettings>()
        ?? throw new InvalidOperationException("Missing Database configuration.");
    // The startup handshake can wait for the connection timeout even after cancellation.
    // Keep that wait within the job budget and below Compose's 30-second stop grace period.
    await using NpgsqlDataSource source = await settings.CreateDataSourceAsync(
        DatabaseSchema.Owner, token, maxConnectTimeoutSeconds: Math.Min(timeoutSeconds, 20));
    var options = new DbContextOptionsBuilder<AccordryDbContext>();
    options.UseNpgsql(source).UseAsyncSeeding(RuntimePrivileges.ApplyAsync);
    await using var context = new AccordryDbContext(options.Options);
    if (args.Length > 0)
    {
        return await DeliveryCommands.ExecuteAsync(context, args, token);
    }

    var keys = KeyRingBootstrap.FromConfiguration(
        configuration["DataProtection:CertificatePath"], configuration["DataProtection:LocalCertificatePath"]);
    await DatabaseMigration.ApplyAsync(context, keys, token);
    Console.WriteLine("Accordry database migrations complete.");
    return 0;
}
