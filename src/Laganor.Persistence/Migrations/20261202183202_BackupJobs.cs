using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261202183202_BackupJobs : Migration
{
    internal const string MigrateSchedulesToJobs = """
        INSERT INTO backup_jobs (source_id, id, name, normalized_name, kind, enabled, schedule, scope, parallelism, rules, retry, stop_after_seconds, alert_after_seconds, targets, created_utc, updated_utc, version)
        SELECT p.id,
               'full',
               'Full backup',
               'FULL BACKUP',
               'full',
               1,
               json_object(
                   'repeat', 'cron',
                   'days', json('["monday","tuesday","wednesday","thursday","friday","saturday","sunday"]'),
                   'at', '03:00:00',
                   'interval', 1,
                   'cron', COALESCE(NULLIF(TRIM(p.cron), ''), (SELECT json_extract(s.document, '$.cron') FROM settings s WHERE s.section = 'schedule'), '0 0 3 * * ?')),
               '{"mode":"all","databases":[]}',
               1,
               json_object(
                   'onlyInWindow', json('false'),
                   'verifyAfterBackup', json(CASE WHEN COALESCE((SELECT json_extract(s.document, '$.verifyAfterBackup') FROM settings s WHERE s.section = 'backup'), 1) THEN 'true' ELSE 'false' END),
                   'fullWhenChainBroken', json('true'),
                   'runMissedStart', json('false'),
                   'copyOnly', NULL),
               '{"attempts":0,"delay":"00:00:00"}',
               NULL,
               NULL,
               '[]',
               p.created_utc,
               p.created_utc,
               1
        FROM server_profiles p
        WHERE NOT EXISTS (SELECT 1 FROM backup_jobs j WHERE j.source_id = p.id);
        """;

    internal const string AttributeHistoryToJobs = """
        UPDATE catalog_artifacts SET job_id = 'full' WHERE job_id IS NULL AND source_id IN (SELECT id FROM server_profiles);
        UPDATE backup_runs SET job_id = 'full', job_name = 'Full backup', job_kind = 'full' WHERE job_id IS NULL AND server_id IN (SELECT id FROM server_profiles);
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "backup_window",
            table: "server_profiles",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "objective_max_data_loss_minutes",
            table: "server_profiles",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "objective_max_downtime_minutes",
            table: "server_profiles",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "paused_until_utc",
            table: "server_profiles",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "copy_only",
            table: "catalog_artifacts",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "job_id",
            table: "catalog_artifacts",
            type: "TEXT",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "job_id",
            table: "backup_runs",
            type: "TEXT",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "job_kind",
            table: "backup_runs",
            type: "TEXT",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "job_name",
            table: "backup_runs",
            type: "TEXT",
            maxLength: 128,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "stop_reason",
            table: "backup_runs",
            type: "TEXT",
            maxLength: 128,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "attempts",
            table: "backup_run_databases",
            type: "INTEGER",
            nullable: false,
            defaultValue: 1);

        migrationBuilder.AddColumn<string>(
            name: "backup_kind",
            table: "backup_run_databases",
            type: "TEXT",
            maxLength: 32,
            nullable: false,
            defaultValue: "full");

        migrationBuilder.AddColumn<string>(
            name: "chain_code",
            table: "backup_run_databases",
            type: "TEXT",
            maxLength: 128,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "backup_jobs",
            columns: table => new
            {
                source_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                normalized_name = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                schedule = table.Column<string>(type: "TEXT", nullable: false),
                scope = table.Column<string>(type: "TEXT", nullable: false),
                parallelism = table.Column<int>(type: "INTEGER", nullable: false),
                rules = table.Column<string>(type: "TEXT", nullable: false),
                retry = table.Column<string>(type: "TEXT", nullable: false),
                stop_after_seconds = table.Column<long>(type: "INTEGER", nullable: true),
                alert_after_seconds = table.Column<long>(type: "INTEGER", nullable: true),
                targets = table.Column<string>(type: "TEXT", nullable: false),
                created_utc = table.Column<long>(type: "INTEGER", nullable: false),
                updated_utc = table.Column<long>(type: "INTEGER", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_backup_jobs", x => new { x.source_id, x.id });
                table.ForeignKey(
                    name: "fk_backup_jobs_server_profiles",
                    column: x => x.source_id,
                    principalTable: "server_profiles",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "backup_job_states",
            columns: table => new
            {
                source_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                job_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                last_scheduled_utc = table.Column<long>(type: "INTEGER", nullable: true),
                last_started_utc = table.Column<long>(type: "INTEGER", nullable: true),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_backup_job_states", x => new { x.source_id, x.job_id });
                table.ForeignKey(
                    name: "fk_backup_job_states_backup_jobs",
                    columns: x => new { x.source_id, x.job_id },
                    principalTable: "backup_jobs",
                    principalColumns: new[] { "source_id", "id" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_catalog_artifacts_source_id_job_id_started_utc",
            table: "catalog_artifacts",
            columns: new[] { "source_id", "job_id", "started_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_backup_runs_server_id_job_id_started_utc",
            table: "backup_runs",
            columns: new[] { "server_id", "job_id", "started_utc" });

        migrationBuilder.CreateIndex(
            name: "ux_backup_jobs_source_id_normalized_name",
            table: "backup_jobs",
            columns: new[] { "source_id", "normalized_name" },
            unique: true);
        migrationBuilder.Sql(MigrateSchedulesToJobs);
        migrationBuilder.Sql(AttributeHistoryToJobs);

        migrationBuilder.DropColumn(
            name: "cron",
            table: "server_profiles");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "backup_job_states");

        migrationBuilder.DropTable(
            name: "backup_jobs");

        migrationBuilder.DropIndex(
            name: "ix_catalog_artifacts_source_id_job_id_started_utc",
            table: "catalog_artifacts");

        migrationBuilder.DropIndex(
            name: "ix_backup_runs_server_id_job_id_started_utc",
            table: "backup_runs");

        migrationBuilder.DropColumn(
            name: "backup_window",
            table: "server_profiles");

        migrationBuilder.DropColumn(
            name: "objective_max_data_loss_minutes",
            table: "server_profiles");

        migrationBuilder.DropColumn(
            name: "objective_max_downtime_minutes",
            table: "server_profiles");

        migrationBuilder.DropColumn(
            name: "paused_until_utc",
            table: "server_profiles");

        migrationBuilder.DropColumn(
            name: "copy_only",
            table: "catalog_artifacts");

        migrationBuilder.DropColumn(
            name: "job_id",
            table: "catalog_artifacts");

        migrationBuilder.DropColumn(
            name: "job_id",
            table: "backup_runs");

        migrationBuilder.DropColumn(
            name: "job_kind",
            table: "backup_runs");

        migrationBuilder.DropColumn(
            name: "job_name",
            table: "backup_runs");

        migrationBuilder.DropColumn(
            name: "stop_reason",
            table: "backup_runs");

        migrationBuilder.DropColumn(
            name: "attempts",
            table: "backup_run_databases");

        migrationBuilder.DropColumn(
            name: "backup_kind",
            table: "backup_run_databases");

        migrationBuilder.DropColumn(
            name: "chain_code",
            table: "backup_run_databases");

        migrationBuilder.AddColumn<string>(
            name: "cron",
            table: "server_profiles",
            type: "TEXT",
            maxLength: 128,
            nullable: true);
    }
}
