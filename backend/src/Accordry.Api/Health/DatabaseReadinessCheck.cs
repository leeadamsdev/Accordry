using System.Security.Cryptography;
using Accordry.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Accordry.Api.Health;

internal sealed class DatabaseReadinessCheck(AccordryDbContext db, IDataProtectionProvider provider) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        try
        {
            await db.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                if (!await DatabaseSchema.HasApplicationSchemaAsync(db.Database.GetDbConnection(), cancellationToken))
                {
                    return HealthCheckResult.Unhealthy("Invalid application schema.");
                }

                // Check account read access in the same round trip. An empty accounts table is valid.
                var storedKey = await db.DataProtectionKeys
                    .Where(key => !string.IsNullOrEmpty(key.Xml))
                    .Select(key => new { key.Id, HasAccounts = db.Users.Any() })
                    .FirstOrDefaultAsync(cancellationToken);
                if (storedKey is null)
                {
                    return HealthCheckResult.Unhealthy("Missing persisted key ring.");
                }
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }

            cancellationToken.ThrowIfCancellationRequested();
            provider.CreateProtector("Accordry.Readiness").Protect("ready");
            return HealthCheckResult.Healthy();
        }
        catch (CryptographicException)
        {
            return HealthCheckResult.Unhealthy("Key ring unavailable.");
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
