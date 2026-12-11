using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261203224305_NotificationChannels : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DELETE FROM settings WHERE section = 'notifications';");

        migrationBuilder.CreateTable(
            name: "notification_channels",
            columns: table => new
            {
                id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                normalized_name = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                settings = table.Column<string>(type: "TEXT", nullable: false),
                enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                language = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                events = table.Column<string>(type: "TEXT", nullable: false),
                source_ids = table.Column<string>(type: "TEXT", nullable: true),
                created_utc = table.Column<long>(type: "INTEGER", nullable: false),
                updated_utc = table.Column<long>(type: "INTEGER", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_notification_channels", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "notification_deliveries",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                channel_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                channel_name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                channel_kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                event_kind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                source_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                outcome = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                error_code = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                detail = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                attempts = table.Column<int>(type: "INTEGER", nullable: false),
                occurred_utc = table.Column<long>(type: "INTEGER", nullable: false),
                finished_utc = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_notification_deliveries", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ux_notification_channels_normalized_name",
            table: "notification_channels",
            column: "normalized_name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_notification_deliveries_channel_id",
            table: "notification_deliveries",
            column: "channel_id");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "notification_channels");

        migrationBuilder.DropTable(
            name: "notification_deliveries");
    }
}
