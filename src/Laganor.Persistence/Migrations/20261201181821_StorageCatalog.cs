using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laganor.Persistence.Migrations;

public partial class _20261201181821_StorageCatalog : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "storage_target_ids",
            table: "server_profiles",
            type: "TEXT",
            nullable: false,
            defaultValue: "[]");

        migrationBuilder.AddColumn<string>(
            name: "artifact_id",
            table: "backup_run_databases",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "copies",
            table: "backup_run_databases",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "catalog_artifacts",
            columns: table => new
            {
                artifact_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                source_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                engine_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                unit = table.Column<string>(type: "TEXT", nullable: false),
                unit_kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                backup_kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                method_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                started_utc = table.Column<long>(type: "INTEGER", nullable: false),
                finished_utc = table.Column<long>(type: "INTEGER", nullable: false),
                plaintext_size = table.Column<long>(type: "INTEGER", nullable: false),
                plaintext_sha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                encrypted = table.Column<bool>(type: "INTEGER", nullable: false),
                key_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                chunk_size = table.Column<int>(type: "INTEGER", nullable: true),
                product_version = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                parent_artifact_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                engine_metadata = table.Column<string>(type: "TEXT", nullable: false),
                parts = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_catalog_artifacts", x => x.artifact_id);
            });

        migrationBuilder.CreateTable(
            name: "storage_targets",
            columns: table => new
            {
                id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                normalized_name = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                settings = table.Column<string>(type: "TEXT", nullable: false),
                enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                retention = table.Column<string>(type: "TEXT", nullable: true),
                bandwidth_limit_bytes_per_second = table.Column<long>(type: "INTEGER", nullable: true),
                retry = table.Column<string>(type: "TEXT", nullable: false),
                created_utc = table.Column<long>(type: "INTEGER", nullable: false),
                updated_utc = table.Column<long>(type: "INTEGER", nullable: false),
                version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_storage_targets", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "catalog_copies",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                artifact_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                target_id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                state = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                manifest_key = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                data_object_key = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                ciphertext_size = table.Column<long>(type: "INTEGER", nullable: false),
                ciphertext_sha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                parts = table.Column<string>(type: "TEXT", nullable: false),
                created_utc = table.Column<long>(type: "INTEGER", nullable: false),
                committed_utc = table.Column<long>(type: "INTEGER", nullable: true),
                state_changed_utc = table.Column<long>(type: "INTEGER", nullable: false),
                error_code = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                retain_until_utc = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_catalog_copies", x => x.id);
                table.ForeignKey(
                    name: "fk_catalog_copies_catalog_artifacts",
                    column: x => x.artifact_id,
                    principalTable: "catalog_artifacts",
                    principalColumn: "artifact_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_backup_run_databases_artifact_id",
            table: "backup_run_databases",
            column: "artifact_id");

        migrationBuilder.CreateIndex(
            name: "ix_catalog_artifacts_source_id_unit_started_utc",
            table: "catalog_artifacts",
            columns: new[] { "source_id", "unit", "started_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_catalog_artifacts_started_utc",
            table: "catalog_artifacts",
            column: "started_utc");

        migrationBuilder.CreateIndex(
            name: "ix_catalog_copies_target_id_state",
            table: "catalog_copies",
            columns: new[] { "target_id", "state" });

        migrationBuilder.CreateIndex(
            name: "ux_catalog_copies_artifact_id_target_id",
            table: "catalog_copies",
            columns: new[] { "artifact_id", "target_id" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_storage_targets_kind",
            table: "storage_targets",
            column: "kind");

        migrationBuilder.CreateIndex(
            name: "ux_storage_targets_normalized_name",
            table: "storage_targets",
            column: "normalized_name",
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "catalog_copies");

        migrationBuilder.DropTable(
            name: "storage_targets");

        migrationBuilder.DropTable(
            name: "catalog_artifacts");

        migrationBuilder.DropIndex(
            name: "ix_backup_run_databases_artifact_id",
            table: "backup_run_databases");

        migrationBuilder.DropColumn(
            name: "storage_target_ids",
            table: "server_profiles");

        migrationBuilder.DropColumn(
            name: "artifact_id",
            table: "backup_run_databases");

        migrationBuilder.DropColumn(
            name: "copies",
            table: "backup_run_databases");
    }
}
