using System.Data;
using System.Data.Common;

namespace Accordry.Persistence;

public static class DatabaseSchema
{
    public const string Owner = "accordry_migrator";

    public static async Task<bool> HasApplicationSchemaAsync(DbConnection connection, CancellationToken token)
    {
        return await GetSchemaOwnerAsync(connection, token) == Owner;
    }

    public static async Task<string?> GetSchemaOwnerAsync(DbConnection connection, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using DataTable schemas = await connection.GetSchemaAsync("Schemata", token);
        DataRow? schema = schemas.Rows.Cast<DataRow>().SingleOrDefault(row =>
            row.Field<string>("schema_name") == AccordryDbContext.Schema);
        return schema?.Field<string>("schema_owner");
    }
}
