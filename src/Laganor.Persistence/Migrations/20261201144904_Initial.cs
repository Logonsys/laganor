using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261201144904_Initial : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "server_profiles",
            columns: table => new
            {
                id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                normalized_name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                engine = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                connection_host = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                connection_port = table.Column<int>(type: "INTEGER", nullable: true),
                connection_user_name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                connection_password_secret_name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                connection_timeout_seconds = table.Column<int>(type: "INTEGER", nullable: false),
                database_selection = table.Column<string>(type: "TEXT", nullable: false),
                engine_settings = table.Column<string>(type: "TEXT", nullable: false),
                staging_directory = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                server_staging_directory = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                storage_prefix = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                cron = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                created_utc = table.Column<long>(type: "INTEGER", nullable: false),
                updated_utc = table.Column<long>(type: "INTEGER", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_server_profiles", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "settings",
            columns: table => new
            {
                section = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                schema_version = table.Column<int>(type: "INTEGER", nullable: false),
                document = table.Column<string>(type: "TEXT", nullable: false),
                updated_utc = table.Column<long>(type: "INTEGER", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_settings", x => x.section);
            });

        migrationBuilder.CreateIndex(
            name: "ix_server_profiles_engine",
            table: "server_profiles",
            column: "engine");

        migrationBuilder.CreateIndex(
            name: "ux_server_profiles_normalized_name",
            table: "server_profiles",
            column: "normalized_name",
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "server_profiles");

        migrationBuilder.DropTable(
            name: "settings");
    }
}
