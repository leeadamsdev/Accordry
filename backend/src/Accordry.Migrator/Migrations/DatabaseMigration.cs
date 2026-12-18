using System.Data.Common;
using Accordry.Migrator.DataProtection;
using Accordry.Persistence;
using Medallion.Threading.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Accordry.Migrator.Migrations;

internal static class DatabaseMigration
{
    public static async Task ApplyAsync(AccordryDbContext context, KeyRingBootstrap keys, CancellationToken token)
    {
        // Open first so a misconfigured target cannot trigger automatic database creation.
        await context.Database.OpenConnectionAsync(token);
        try
        {
            DbConnection connection = context.Database.GetDbConnection();
            // The history-table lock is transactional. Hold the same session across all migrations.
            var migrationLock = new PostgresDistributedLock(new PostgresAdvisoryLockKey("accordry"), connection);
            await using PostgresDistributedLockHandle handle = await migrationLock.AcquireAsync(cancellationToken: token);

            if (await DatabaseSchema.GetSchemaOwnerAsync(connection, token) is not (null or DatabaseSchema.Owner))
            {
                throw new InvalidOperationException("The application schema has an unexpected owner.");
            }

            await context.Database.MigrateAsync(token);
            if (!await DatabaseSchema.HasApplicationSchemaAsync(connection, token))
            {
                throw new InvalidOperationException("The migrated application schema is missing or has an unexpected owner.");
            }

            await keys.EnsureAsync(context, token);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }
}
