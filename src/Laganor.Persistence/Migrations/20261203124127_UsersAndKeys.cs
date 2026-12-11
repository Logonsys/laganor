using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261203124127_UsersAndKeys : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "console_sign_in",
            table: "users",
            type: "INTEGER",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<string>(
            name: "last_sign_in_address",
            table: "users",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "password_change_required",
            table: "users",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "console_sign_in",
            table: "users");

        migrationBuilder.DropColumn(
            name: "last_sign_in_address",
            table: "users");

        migrationBuilder.DropColumn(
            name: "password_change_required",
            table: "users");
    }
}
