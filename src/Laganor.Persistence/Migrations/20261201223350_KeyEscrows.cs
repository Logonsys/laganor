using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261201223350_KeyEscrows : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "key_escrows",
            columns: table => new
            {
                key_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                exported_utc = table.Column<long>(type: "INTEGER", nullable: true),
                exported_by = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                confirmed_utc = table.Column<long>(type: "INTEGER", nullable: true),
                confirmed_by = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_key_escrows", x => x.key_id);
            });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "key_escrows");
    }
}
