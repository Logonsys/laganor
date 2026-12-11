using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261202003110_SetupAndSecondFactor : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "language",
            table: "users",
            type: "TEXT",
            maxLength: 8,
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "second_factor_enabled_utc",
            table: "users",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "second_factor_last_step",
            table: "users",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "recovery_codes",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                user_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                code_hash = table.Column<byte[]>(type: "BLOB", nullable: false),
                created_utc = table.Column<long>(type: "INTEGER", nullable: false),
                used_utc = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_recovery_codes", x => x.id);
                table.ForeignKey(
                    name: "fk_recovery_codes_users",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "setup_state",
            columns: table => new
            {
                id = table.Column<int>(type: "INTEGER", nullable: false),
                escrow_skipped_utc = table.Column<long>(type: "INTEGER", nullable: true),
                escrow_skipped_by = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                network_confirmed_utc = table.Column<long>(type: "INTEGER", nullable: true),
                network_confirmed_by = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                authenticator_requested = table.Column<bool>(type: "INTEGER", nullable: false),
                finished_utc = table.Column<long>(type: "INTEGER", nullable: true),
                finished_by = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_setup_state", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ux_recovery_codes_user_id_code_hash",
            table: "recovery_codes",
            columns: new[] { "user_id", "code_hash" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "recovery_codes");

        migrationBuilder.DropTable(
            name: "setup_state");

        migrationBuilder.DropColumn(
            name: "language",
            table: "users");

        migrationBuilder.DropColumn(
            name: "second_factor_enabled_utc",
            table: "users");

        migrationBuilder.DropColumn(
            name: "second_factor_last_step",
            table: "users");
    }
}
