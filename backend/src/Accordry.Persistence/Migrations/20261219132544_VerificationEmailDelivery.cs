using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accordry.Persistence.Migrations;

/// <inheritdoc />
internal sealed partial class _20261219132544_VerificationEmailDelivery : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "email_attempts",
            schema: "accordry",
            table: "delivery_outbox",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<Guid>(
            name: "email_claim_id",
            schema: "accordry",
            table: "delivery_outbox",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "email_due_at",
            schema: "accordry",
            table: "delivery_outbox",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "email_state",
            schema: "accordry",
            table: "delivery_outbox",
            type: "character varying(16)",
            maxLength: 16,
            nullable: true);

        migrationBuilder.AddColumn<byte[]>(
            name: "protected_email",
            schema: "accordry",
            table: "delivery_outbox",
            type: "bytea",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_delivery_outbox_email_due_at_id",
            schema: "accordry",
            table: "delivery_outbox",
            columns: ["email_due_at", "id"]);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_delivery_outbox_email_due_at_id",
            schema: "accordry",
            table: "delivery_outbox");

        migrationBuilder.DropColumn(
            name: "email_attempts",
            schema: "accordry",
            table: "delivery_outbox");

        migrationBuilder.DropColumn(
            name: "email_claim_id",
            schema: "accordry",
            table: "delivery_outbox");

        migrationBuilder.DropColumn(
            name: "email_due_at",
            schema: "accordry",
            table: "delivery_outbox");

        migrationBuilder.DropColumn(
            name: "email_state",
            schema: "accordry",
            table: "delivery_outbox");

        migrationBuilder.DropColumn(
            name: "protected_email",
            schema: "accordry",
            table: "delivery_outbox");
    }
}
