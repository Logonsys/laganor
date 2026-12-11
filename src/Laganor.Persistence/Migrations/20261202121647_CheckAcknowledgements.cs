using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261202121647_CheckAcknowledgements : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "check_acknowledgements",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                source_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                kind = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                finding = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                acknowledged_by = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                acknowledged_utc = table.Column<long>(type: "INTEGER", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_check_acknowledgements", x => x.id);
                table.ForeignKey(
                    name: "fk_check_acknowledgements_server_profiles",
                    column: x => x.source_id,
                    principalTable: "server_profiles",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ux_check_acknowledgements_source_id_kind_finding",
            table: "check_acknowledgements",
            columns: new[] { "source_id", "kind", "finding" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "check_acknowledgements");
    }
}
