using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accordry.Persistence.Migrations;

/// <inheritdoc />
internal sealed partial class _20261219134900_PendingEmailVerification : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "pending_verifications",
            schema: "accordry",
            columns: table => new
            {
                account_id = table.Column<Guid>(type: "uuid", nullable: false),
                delivery_id = table.Column<Guid>(type: "uuid", nullable: false),
                requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_pending_verifications", x => x.account_id);
                table.ForeignKey(
                    name: "FK_pending_verifications_accounts_account_id",
                    column: x => x.account_id,
                    principalSchema: "accordry",
                    principalTable: "accounts",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_pending_verifications_delivery_id",
            schema: "accordry",
            table: "pending_verifications",
            column: "delivery_id",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "pending_verifications",
            schema: "accordry");
    }
}
