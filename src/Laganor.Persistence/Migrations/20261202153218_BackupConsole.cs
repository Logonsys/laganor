using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261202153218_BackupConsole : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "retention_error",
            table: "backup_runs",
            type: "TEXT",
            maxLength: 128,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "started_by",
            table: "backup_runs",
            type: "TEXT",
            maxLength: 256,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "source_check_runs",
            columns: table => new
            {
                source_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                run_utc = table.Column<long>(type: "INTEGER", nullable: false),
                started_by = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                checks = table.Column<string>(type: "TEXT", nullable: false),
                errors = table.Column<int>(type: "INTEGER", nullable: false),
                warnings = table.Column<int>(type: "INTEGER", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_source_check_runs", x => x.source_id);
                table.ForeignKey(
                    name: "fk_source_check_runs_server_profiles",
                    column: x => x.source_id,
                    principalTable: "server_profiles",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "source_check_runs");

        migrationBuilder.DropColumn(
            name: "retention_error",
            table: "backup_runs");

        migrationBuilder.DropColumn(
            name: "started_by",
            table: "backup_runs");
    }
}
