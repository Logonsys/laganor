using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261208111401_SingleSignOn : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "external_issuer",
            table: "users",
            type: "TEXT",
            maxLength: 512,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "external_subject",
            table: "users",
            type: "TEXT",
            maxLength: 255,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ux_users_external_issuer_external_subject",
            table: "users",
            columns: new[] { "external_issuer", "external_subject" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ux_users_external_issuer_external_subject",
            table: "users");

        migrationBuilder.DropColumn(
            name: "external_issuer",
            table: "users");

        migrationBuilder.DropColumn(
            name: "external_subject",
            table: "users");
    }
}
