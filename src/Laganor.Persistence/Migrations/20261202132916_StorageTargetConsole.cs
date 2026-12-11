using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261202132916_StorageTargetConsole : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "bandwidth_window",
            table: "storage_targets",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "storage_target_acknowledgements",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                target_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                kind = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                finding = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                acknowledged_by = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                acknowledged_utc = table.Column<long>(type: "INTEGER", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_storage_target_acknowledgements", x => x.id);
                table.ForeignKey(
                    name: "fk_storage_target_acknowledgements_storage_targets",
                    column: x => x.target_id,
                    principalTable: "storage_targets",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ux_storage_target_acknowledgements_target_id_kind_finding",
            table: "storage_target_acknowledgements",
            columns: new[] { "target_id", "kind", "finding" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "storage_target_acknowledgements");

        migrationBuilder.DropColumn(
            name: "bandwidth_window",
            table: "storage_targets");
    }
}
