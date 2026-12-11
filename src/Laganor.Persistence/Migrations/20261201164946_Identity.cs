using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261201164946_Identity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "users",
            columns: table => new
            {
                id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                user_name = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                normalized_user_name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                display_name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                role = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                password_hash = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                created_utc = table.Column<long>(type: "INTEGER", nullable: false),
                updated_utc = table.Column<long>(type: "INTEGER", nullable: false),
                password_changed_utc = table.Column<long>(type: "INTEGER", nullable: true),
                last_sign_in_utc = table.Column<long>(type: "INTEGER", nullable: true),
                failed_sign_in_count = table.Column<int>(type: "INTEGER", nullable: false),
                lockout_until_utc = table.Column<long>(type: "INTEGER", nullable: true),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_users", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "api_tokens",
            columns: table => new
            {
                id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                user_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                token_prefix = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                token_hash = table.Column<byte[]>(type: "BLOB", nullable: false),
                role = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                created_utc = table.Column<long>(type: "INTEGER", nullable: false),
                expires_utc = table.Column<long>(type: "INTEGER", nullable: true),
                last_used_utc = table.Column<long>(type: "INTEGER", nullable: true),
                last_used_address = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                revoked_utc = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_api_tokens", x => x.id);
                table.ForeignKey(
                    name: "fk_api_tokens_users",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "sessions",
            columns: table => new
            {
                id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                token_hash = table.Column<byte[]>(type: "BLOB", nullable: false),
                user_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                created_utc = table.Column<long>(type: "INTEGER", nullable: false),
                last_seen_utc = table.Column<long>(type: "INTEGER", nullable: false),
                source_address = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                user_agent = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_sessions", x => x.id);
                table.ForeignKey(
                    name: "fk_sessions_users",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_api_tokens_user_id",
            table: "api_tokens",
            column: "user_id");

        migrationBuilder.CreateIndex(
            name: "ux_api_tokens_token_hash",
            table: "api_tokens",
            column: "token_hash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_sessions_user_id",
            table: "sessions",
            column: "user_id");

        migrationBuilder.CreateIndex(
            name: "ux_sessions_token_hash",
            table: "sessions",
            column: "token_hash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_users_role_enabled",
            table: "users",
            columns: new[] { "role", "enabled" });

        migrationBuilder.CreateIndex(
            name: "ux_users_normalized_user_name",
            table: "users",
            column: "normalized_user_name",
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "api_tokens");

        migrationBuilder.DropTable(
            name: "sessions");

        migrationBuilder.DropTable(
            name: "users");
    }
}
