using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261204011926_JobAlarmState : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "alerted_utc",
            table: "backup_job_states",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "last_skip_reason",
            table: "backup_job_states",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "last_skipped_utc",
            table: "backup_job_states",
            type: "INTEGER",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "alerted_utc",
            table: "backup_job_states");

        migrationBuilder.DropColumn(
            name: "last_skip_reason",
            table: "backup_job_states");

        migrationBuilder.DropColumn(
            name: "last_skipped_utc",
            table: "backup_job_states");
    }
}
