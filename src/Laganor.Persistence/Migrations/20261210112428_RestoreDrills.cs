using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261210112428_RestoreDrills : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "restore_drill",
            table: "server_profiles",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "drill_runs",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                operation_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                source_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                source_name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                trigger = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                started_by = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                started_utc = table.Column<long>(type: "INTEGER", nullable: false),
                finished_utc = table.Column<long>(type: "INTEGER", nullable: true),
                outcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                error_code = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                settings = table.Column<string>(type: "TEXT", nullable: false),
                items = table.Column<string>(type: "TEXT", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_drill_runs", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_drill_runs_outcome",
            table: "drill_runs",
            column: "outcome");

        migrationBuilder.CreateIndex(
            name: "ix_drill_runs_source_id_started_utc",
            table: "drill_runs",
            columns: new[] { "source_id", "started_utc" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "drill_runs");

        migrationBuilder.DropColumn(
            name: "restore_drill",
            table: "server_profiles");
    }
}
