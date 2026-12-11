using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261203203934_ArtifactHold : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "held_by",
            table: "catalog_artifacts",
            type: "TEXT",
            maxLength: 128,
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "held_utc",
            table: "catalog_artifacts",
            type: "INTEGER",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "held_by",
            table: "catalog_artifacts");

        migrationBuilder.DropColumn(
            name: "held_utc",
            table: "catalog_artifacts");
    }
}
