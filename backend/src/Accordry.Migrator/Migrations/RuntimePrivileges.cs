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
        var outbox = new GrantObjects.Tables([new ObjectName([schema, new Ident("delivery_outbox")])]);
        var pending = new GrantObjects.Tables([
            new ObjectName([schema, new Ident("pending_verifications")]),
            new ObjectName([schema, new Ident("pending_password_resets")])
        ]);

        await GrantAsync(new GrantObjects.Schema([new ObjectName(schema)]), [new Privilege.Usage()]);
        await GrantAsync(new GrantObjects.Tables([accounts]),
            [new Privilege.Select(), new Privilege.Insert(), new Privilege.Update(null)]);
        await GrantAsync(new GrantObjects.Tables([keys]), [new Privilege.Select(), new Privilege.Insert()]);
        await GrantAsync(new GrantObjects.Tables([audit]), [new Privilege.Insert()]);
        await GrantAsync(outbox, [new Privilege.Insert()]);
        await GrantAsync(pending, [new Privilege.Select(), new Privilege.Insert(), new Privilege.Delete()]);
        await GrantAsync(new GrantObjects.Schema([new ObjectName(schema)]), [new Privilege.Usage()], "accordry_worker");
        await GrantAsync(pending, [new Privilege.Select([new Ident("delivery_id")])], "accordry_worker");
        await GrantAsync(outbox, [new Privilege.Select(), new Privilege.Update([
            new Ident("state"), new Ident("attempts"), new Ident("claim_id"), new Ident("received_at"), new Ident("available_at"),
            new Ident("email_state"), new Ident("email_attempts"), new Ident("email_claim_id"), new Ident("email_due_at"),
            new Ident("protected_email")
        ])], "accordry_worker");

        async Task GrantAsync(GrantObjects objects, Sequence<Privilege> actions, string role = "accordry_api")
        {
            var grant = new Statement.Grant(new Privileges.Actions(actions), objects,
                [new Ident(role)], WithGrantOption: false);
            await using DbCommand command = context.Database.GetDbConnection().CreateCommand();
            command.Transaction = context.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = grant.ToSql();
            await command.ExecuteNonQueryAsync(token);
        }
    }
}
