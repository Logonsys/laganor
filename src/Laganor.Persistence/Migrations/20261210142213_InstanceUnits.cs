using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261210142213_InstanceUnits : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "unit",
            table: "backup_jobs",
            type: "TEXT",
            maxLength: 32,
            nullable: false,
            defaultValue: "database");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "unit",
            table: "backup_jobs");
    }
}
