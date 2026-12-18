using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Accordry.Persistence;

public static class DatabaseMigration
{
    public const string Owner = "accordry_migrator";

    public static async Task<bool> HasApplicationSchemaAsync(DbConnection connection, CancellationToken token)
    {
        return await GetSchemaOwnerAsync(connection, token) == Owner;
    }

    private static async Task<string?> GetSchemaOwnerAsync(DbConnection connection, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using DataTable schemas = await connection.GetSchemaAsync("Schemata", token);
        DataRow? schema = schemas.Rows.Cast<DataRow>().SingleOrDefault(row =>
            row.Field<string>("schema_name") == AccordryDbContext.Schema);
        return schema?.Field<string>("schema_owner");
    }

    public static async Task ApplyAsync(AccordryDbContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        // Open first so a misconfigured target cannot trigger automatic database creation.
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            DbConnection connection = context.Database.GetDbConnection();
            // EnsureSchema accepts an existing schema regardless of its owner.
            if (await GetSchemaOwnerAsync(connection, cancellationToken) is not (null or Owner))
            {
                throw new InvalidOperationException("The application schema has an unexpected owner.");
            }

            // Npgsql coordinates concurrent migrations through the migration history table.
            await context.Database.MigrateAsync(cancellationToken);
            if (!await HasApplicationSchemaAsync(connection, cancellationToken))
            {
                throw new InvalidOperationException("The migrated application schema is missing or has an unexpected owner.");
            }
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }
}
