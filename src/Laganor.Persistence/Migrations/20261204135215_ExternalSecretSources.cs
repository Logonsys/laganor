using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261204135215_ExternalSecretSources : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "secret_sources",
            columns: table => new
            {
                id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                normalized_name = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                settings = table.Column<string>(type: "TEXT", nullable: false),
                enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                refresh_minutes = table.Column<int>(type: "INTEGER", nullable: false),
                max_stale_hours = table.Column<int>(type: "INTEGER", nullable: false),
                created_utc = table.Column<long>(type: "INTEGER", nullable: false),
                updated_utc = table.Column<long>(type: "INTEGER", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_secret_sources", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "secret_references",
            columns: table => new
            {
                secret_name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                source_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                path = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                field = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                updated_utc = table.Column<long>(type: "INTEGER", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_secret_references", x => x.secret_name);
                table.ForeignKey(
                    name: "fk_secret_references_secret_sources",
                    column: x => x.source_id,
                    principalTable: "secret_sources",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ix_secret_references_source_id",
            table: "secret_references",
            column: "source_id");

        migrationBuilder.CreateIndex(
            name: "ux_secret_sources_normalized_name",
            table: "secret_sources",
            column: "normalized_name",
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "secret_references");

        migrationBuilder.DropTable(
            name: "secret_sources");
    }
}
