using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261203031649_RestoreRuns : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "restore_runs",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                operation_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                source_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                source_name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                engine_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                database_name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                target_source_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                target_source_name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                target_database = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                mode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                point_kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                requested_point_utc = table.Column<long>(type: "INTEGER", nullable: true),
                restored_point_utc = table.Column<long>(type: "INTEGER", nullable: true),
                stops_at_point = table.Column<bool>(type: "INTEGER", nullable: false),
                drill = table.Column<bool>(type: "INTEGER", nullable: false),
                check_requested = table.Column<bool>(type: "INTEGER", nullable: false),
                leave_restoring = table.Column<bool>(type: "INTEGER", nullable: false),
                placement = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                steps = table.Column<string>(type: "TEXT", nullable: false),
                step_count = table.Column<int>(type: "INTEGER", nullable: false),
                download_bytes = table.Column<long>(type: "INTEGER", nullable: false),
                plaintext_bytes = table.Column<long>(type: "INTEGER", nullable: false),
                database_bytes = table.Column<long>(type: "INTEGER", nullable: true),
                outcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                failed_phase = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                failed_step = table.Column<int>(type: "INTEGER", nullable: true),
                error_code = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                error_detail = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                condition = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                check_outcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                check_errors = table.Column<int>(type: "INTEGER", nullable: true),
                staging_removed = table.Column<bool>(type: "INTEGER", nullable: false),
                started_by = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                started_utc = table.Column<long>(type: "INTEGER", nullable: false),
                finished_utc = table.Column<long>(type: "INTEGER", nullable: true),
                download_ms = table.Column<long>(type: "INTEGER", nullable: true),
                restore_ms = table.Column<long>(type: "INTEGER", nullable: true),
                check_ms = table.Column<long>(type: "INTEGER", nullable: true),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_restore_runs", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_restore_runs_engine_id_outcome_finished_utc",
            table: "restore_runs",
            columns: new[] { "engine_id", "outcome", "finished_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_restore_runs_source_id_started_utc",
            table: "restore_runs",
            columns: new[] { "source_id", "started_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_restore_runs_target_source_id_started_utc",
            table: "restore_runs",
            columns: new[] { "target_source_id", "started_utc" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "restore_runs");
    }
}
