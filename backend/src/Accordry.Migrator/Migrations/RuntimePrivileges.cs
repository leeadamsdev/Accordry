using System.Data.Common;
using Accordry.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SqlParser;
using SqlParser.Ast;
using Privilege = SqlParser.Ast.Action;

namespace Accordry.Migrator.Migrations;

// EF invokes this under its migration lock, including when upgrading an existing installation.
internal static class RuntimePrivileges
{
    public static async Task ApplyAsync(DbContext context, bool _, CancellationToken token)
    {
        var schema = new Ident(AccordryDbContext.Schema);
        var accounts = new ObjectName([schema, new Ident("accounts")]);
        var keys = new ObjectName([schema, new Ident("data_protection_keys")]);
        var audit = new ObjectName([schema, new Ident("authentication_events")]);

        await GrantAsync(new GrantObjects.Schema([new ObjectName(schema)]), [new Privilege.Usage()]);
        await GrantAsync(new GrantObjects.Tables([accounts]),
            [new Privilege.Select(), new Privilege.Insert(), new Privilege.Update(null)]);
        await GrantAsync(new GrantObjects.Tables([keys]), [new Privilege.Select(), new Privilege.Insert()]);
        await GrantAsync(new GrantObjects.Tables([audit]), [new Privilege.Insert()]);

        async Task GrantAsync(GrantObjects objects, Sequence<Privilege> actions)
        {
            var grant = new Statement.Grant(new Privileges.Actions(actions), objects,
                [new Ident("accordry_api")], WithGrantOption: false);
            await using DbCommand command = context.Database.GetDbConnection().CreateCommand();
            command.Transaction = context.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = grant.ToSql();
            await command.ExecuteNonQueryAsync(token);
        }
    }
}
