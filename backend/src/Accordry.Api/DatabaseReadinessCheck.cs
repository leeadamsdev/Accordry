using Accordry.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Accordry.Api;

internal sealed class DatabaseReadinessCheck(NpgsqlDataSource source) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        try
        {
            await using NpgsqlConnection connection = await source.OpenConnectionAsync(cancellationToken);
            // A real round trip detects stale pooled connections and an unmigrated database.
            bool valid = await DatabaseMigration.HasApplicationSchemaAsync(connection, cancellationToken);
            return valid ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Invalid application schema.");
        }
        catch (NpgsqlException)
        {
            return HealthCheckResult.Unhealthy("Database unavailable.");
        }
        catch (TimeoutException)
        {
            return HealthCheckResult.Unhealthy("Database timed out.");
        }
    }
}
