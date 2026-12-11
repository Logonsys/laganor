using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261201144922_RunHistoryAndAuditLog : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "audit_log",
            columns: table => new
            {
                sequence = table.Column<long>(type: "INTEGER", nullable: false),
                occurred_utc = table.Column<long>(type: "INTEGER", nullable: false),
                actor_id = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                actor_name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                action = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                target_type = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                target_id = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                outcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                detail = table.Column<string>(type: "TEXT", nullable: true),
                source_address = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                previous_hash = table.Column<byte[]>(type: "BLOB", nullable: false),
                hash = table.Column<byte[]>(type: "BLOB", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_audit_log", x => x.sequence);
            });

        migrationBuilder.Sql(AuditLogTriggers.CreateNoUpdate);
        migrationBuilder.Sql(AuditLogTriggers.CreateNoDelete);

        migrationBuilder.CreateTable(
            name: "backup_runs",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                server_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                server_name = table.Column<string>(type: "TEXT", nullable: false),
                engine_id = table.Column<string>(type: "TEXT", nullable: false),
                trigger = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                outcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                started_utc = table.Column<long>(type: "INTEGER", nullable: false),
                finished_utc = table.Column<long>(type: "INTEGER", nullable: true),
                cancelled = table.Column<bool>(type: "INTEGER", nullable: false),
                failure = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                failure_detail = table.Column<string>(type: "TEXT", nullable: true),
                succeeded_count = table.Column<int>(type: "INTEGER", nullable: false),
                failed_count = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_backup_runs", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "backup_run_databases",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                run_id = table.Column<long>(type: "INTEGER", nullable: false),
                ordinal = table.Column<int>(type: "INTEGER", nullable: false),
                database_name = table.Column<string>(type: "TEXT", nullable: false),
                status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                backup_path = table.Column<string>(type: "TEXT", nullable: true),
                encrypted_path = table.Column<string>(type: "TEXT", nullable: true),
                plain_sha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                storage_object_id = table.Column<string>(type: "TEXT", nullable: true),
                storage_object_name = table.Column<string>(type: "TEXT", nullable: true),
                size_bytes = table.Column<long>(type: "INTEGER", nullable: false),
                duration_ms = table.Column<long>(type: "INTEGER", nullable: false),
                failed_phase = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                error_code = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                error_detail = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_backup_run_databases", x => x.id);
                table.ForeignKey(
                    name: "fk_backup_run_databases_backup_runs",
                    column: x => x.run_id,
                    principalTable: "backup_runs",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_audit_log_action_occurred_utc",
            table: "audit_log",
            columns: new[] { "action", "occurred_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_audit_log_actor_name_occurred_utc",
            table: "audit_log",
            columns: new[] { "actor_name", "occurred_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_audit_log_occurred_utc",
            table: "audit_log",
            column: "occurred_utc");

        migrationBuilder.CreateIndex(
            name: "ix_backup_run_databases_database_name_run_id",
            table: "backup_run_databases",
            columns: new[] { "database_name", "run_id" });

        migrationBuilder.CreateIndex(
            name: "ux_backup_run_databases_run_id_ordinal",
            table: "backup_run_databases",
            columns: new[] { "run_id", "ordinal" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_backup_runs_outcome_started_utc",
            table: "backup_runs",
            columns: new[] { "outcome", "started_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_backup_runs_server_id_started_utc",
            table: "backup_runs",
            columns: new[] { "server_id", "started_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_backup_runs_started_utc_id",
            table: "backup_runs",
            columns: new[] { "started_utc", "id" });

        migrationBuilder.CreateIndex(
            name: "ix_backup_runs_trigger_started_utc",
            table: "backup_runs",
            columns: new[] { "trigger", "started_utc" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(AuditLogTriggers.DropNoUpdate);
        migrationBuilder.Sql(AuditLogTriggers.DropNoDelete);

        migrationBuilder.DropTable(
            name: "audit_log");

        migrationBuilder.DropTable(
            name: "backup_run_databases");

        migrationBuilder.DropTable(
            name: "backup_runs");
    }
}
