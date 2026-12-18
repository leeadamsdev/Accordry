using System.Runtime.InteropServices;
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
    DatabaseSettings settings = configuration.GetRequiredSection("Database").Get<DatabaseSettings>()
        ?? throw new InvalidOperationException("Missing Database configuration.");
    // The startup handshake can wait for the connection timeout even after cancellation.
    // Keep that wait within the job budget and below Compose's 30-second stop grace period.
    await using NpgsqlDataSource source = await settings.CreateDataSourceAsync(
        DatabaseMigration.Owner, timeout.Token, maxConnectTimeoutSeconds: Math.Min(seconds, 20));
    var options = new DbContextOptionsBuilder<AccordryDbContext>();
    options.UseNpgsql(source);
    await using var context = new AccordryDbContext(options.Options);
    await DatabaseMigration.ApplyAsync(context, timeout.Token);
    Console.WriteLine("Accordry database migrations complete.");
    return 0;
}
catch (Exception exception) when (exception.GetBaseException() is TimeoutException or OperationCanceledException)
{
    Console.Error.WriteLine(shutdown.IsCancellationRequested
        ? "Database migration cancelled."
        : "Database migration timed out.");
    return 1;
}
catch (Exception exception)
{
    // Database exceptions may contain sensitive server or connection details.
    Console.Error.WriteLine($"Migration failed ({exception.GetType().Name}, SQLSTATE {(exception as PostgresException)?.SqlState ?? "unavailable"}).");
    return 1;
}
