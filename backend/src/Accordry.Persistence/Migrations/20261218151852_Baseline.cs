using Microsoft.EntityFrameworkCore.Migrations;

namespace Accordry.Persistence.Migrations;

internal sealed partial class _20261218151852_Baseline : Migration
{
    // EF only infers schema creation once there is a table in the model.
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema("accordry");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropSchema("accordry");
    }
}
