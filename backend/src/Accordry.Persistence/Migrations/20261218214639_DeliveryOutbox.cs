using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accordry.Persistence.Migrations;

/// <inheritdoc />
internal sealed partial class _20261218214639_DeliveryOutbox : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "delivery_outbox",
            schema: "accordry",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                attempts = table.Column<int>(type: "integer", nullable: false),
                claim_id = table.Column<Guid>(type: "uuid", nullable: true),
                received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                available_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_delivery_outbox", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "delivery_replays",
            schema: "accordry",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                delivery_id = table.Column<Guid>(type: "uuid", nullable: false),
                occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                actor = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_delivery_replays", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_delivery_outbox_available_at_id",
            schema: "accordry",
            table: "delivery_outbox",
            columns: ["available_at", "id"]);

        migrationBuilder.CreateIndex(
            name: "IX_delivery_outbox_state_created_at",
            schema: "accordry",
            table: "delivery_outbox",
            columns: ["state", "created_at"]);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "delivery_outbox",
            schema: "accordry");

        migrationBuilder.DropTable(
            name: "delivery_replays",
            schema: "accordry");
    }
}
