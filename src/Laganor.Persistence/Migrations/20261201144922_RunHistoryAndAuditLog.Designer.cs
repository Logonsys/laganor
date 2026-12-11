using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

#nullable disable

namespace Laganor.Persistence.Migrations;

[DbContext(typeof(LaganorDbContext))]
[Migration("20261201144922_RunHistoryAndAuditLog")]
partial class _20261201144922_RunHistoryAndAuditLog
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "11.0.0");

        modelBuilder.Entity("Laganor.Persistence.Storage.AuditRecordEntity", b =>
            {
                b.Property<long>("Sequence")
                    .HasColumnType("INTEGER")
                    .HasColumnName("sequence");

                b.Property<string>("Action")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("action");

                b.Property<string>("ActorId")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("actor_id");

                b.Property<string>("ActorName")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("actor_name");

                b.Property<string>("Detail")
                    .HasColumnType("TEXT")
                    .HasColumnName("detail");

                b.Property<byte[]>("Hash")
                    .IsRequired()
                    .HasColumnType("BLOB")
                    .HasColumnName("hash");

                b.Property<long>("OccurredUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("occurred_utc");

                b.Property<string>("Outcome")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("outcome");

                b.Property<byte[]>("PreviousHash")
                    .IsRequired()
                    .HasColumnType("BLOB")
                    .HasColumnName("previous_hash");

                b.Property<string>("SourceAddress")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_address");

                b.Property<string>("TargetId")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("target_id");

                b.Property<string>("TargetType")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("target_type");

                b.HasKey("Sequence")
                    .HasName("pk_audit_log");

                b.HasIndex("OccurredUtc")
                    .HasDatabaseName("ix_audit_log_occurred_utc");

                b.HasIndex("Action", "OccurredUtc")
                    .HasDatabaseName("ix_audit_log_action_occurred_utc");

                b.HasIndex("ActorName", "OccurredUtc")
                    .HasDatabaseName("ix_audit_log_actor_name_occurred_utc");

                b.ToTable("audit_log");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.BackupRunDatabaseEntity", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<string>("BackupPath")
                    .HasColumnType("TEXT")
                    .HasColumnName("backup_path");

                b.Property<string>("DatabaseName")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("database_name");

                b.Property<long>("DurationMs")
                    .HasColumnType("INTEGER")
                    .HasColumnName("duration_ms");

                b.Property<string>("EncryptedPath")
                    .HasColumnType("TEXT")
                    .HasColumnName("encrypted_path");

                b.Property<string>("ErrorCode")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("error_code");

                b.Property<string>("ErrorDetail")
                    .HasColumnType("TEXT")
                    .HasColumnName("error_detail");

                b.Property<string>("FailedPhase")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("failed_phase");

                b.Property<int>("Ordinal")
                    .HasColumnType("INTEGER")
                    .HasColumnName("ordinal");

                b.Property<string>("PlainSha256")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("plain_sha256");

                b.Property<long>("RunId")
                    .HasColumnType("INTEGER")
                    .HasColumnName("run_id");

                b.Property<long>("SizeBytes")
                    .HasColumnType("INTEGER")
                    .HasColumnName("size_bytes");

                b.Property<string>("Status")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("status");

                b.Property<string>("StorageObjectId")
                    .HasColumnType("TEXT")
                    .HasColumnName("storage_object_id");

                b.Property<string>("StorageObjectName")
                    .HasColumnType("TEXT")
                    .HasColumnName("storage_object_name");

                b.HasKey("Id")
                    .HasName("pk_backup_run_databases");

                b.HasIndex("DatabaseName", "RunId")
                    .HasDatabaseName("ix_backup_run_databases_database_name_run_id");

                b.HasIndex("RunId", "Ordinal")
                    .IsUnique()
                    .HasDatabaseName("ux_backup_run_databases_run_id_ordinal");

                b.ToTable("backup_run_databases");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.BackupRunEntity", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<bool>("Cancelled")
                    .HasColumnType("INTEGER")
                    .HasColumnName("cancelled");

                b.Property<string>("EngineId")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("engine_id");

                b.Property<int>("FailedCount")
                    .HasColumnType("INTEGER")
                    .HasColumnName("failed_count");

                b.Property<string>("Failure")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("failure");

                b.Property<string>("FailureDetail")
                    .HasColumnType("TEXT")
                    .HasColumnName("failure_detail");

                b.Property<long?>("FinishedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("finished_utc");

                b.Property<string>("Outcome")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("outcome");

                b.Property<string>("ServerId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("server_id");

                b.Property<string>("ServerName")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("server_name");

                b.Property<long>("StartedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("started_utc");

                b.Property<int>("SucceededCount")
                    .HasColumnType("INTEGER")
                    .HasColumnName("succeeded_count");

                b.Property<string>("Trigger")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("trigger");

                b.HasKey("Id")
                    .HasName("pk_backup_runs");

                b.HasIndex("Outcome", "StartedUtc")
                    .HasDatabaseName("ix_backup_runs_outcome_started_utc");

                b.HasIndex("ServerId", "StartedUtc")
                    .HasDatabaseName("ix_backup_runs_server_id_started_utc");

                b.HasIndex("StartedUtc", "Id")
                    .HasDatabaseName("ix_backup_runs_started_utc_id");

                b.HasIndex("Trigger", "StartedUtc")
                    .HasDatabaseName("ix_backup_runs_trigger_started_utc");

                b.ToTable("backup_runs");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.ServerProfileEntity", b =>
            {
                b.Property<string>("Id")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("id");

                b.Property<string>("ConnectionHost")
                    .IsRequired()
                    .HasMaxLength(255)
                    .HasColumnType("TEXT")
                    .HasColumnName("connection_host");

                b.Property<string>("ConnectionPasswordSecretName")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("connection_password_secret_name");

                b.Property<int?>("ConnectionPort")
                    .HasColumnType("INTEGER")
                    .HasColumnName("connection_port");

                b.Property<int>("ConnectionTimeoutSeconds")
                    .HasColumnType("INTEGER")
                    .HasColumnName("connection_timeout_seconds");

                b.Property<string>("ConnectionUserName")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("connection_user_name");

                b.Property<long>("CreatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("created_utc");

                b.Property<string>("Cron")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("cron");

                b.Property<string>("DatabaseSelection")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("database_selection");

                b.Property<bool>("Enabled")
                    .HasColumnType("INTEGER")
                    .HasColumnName("enabled");

                b.Property<string>("Engine")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("engine");

                b.Property<string>("EngineSettings")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("engine_settings");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("name");

                b.Property<string>("NormalizedName")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("normalized_name");

                b.Property<string>("ServerStagingDirectory")
                    .HasMaxLength(1024)
                    .HasColumnType("TEXT")
                    .HasColumnName("server_staging_directory");

                b.Property<string>("StagingDirectory")
                    .HasMaxLength(1024)
                    .HasColumnType("TEXT")
                    .HasColumnName("staging_directory");

                b.Property<string>("StoragePrefix")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("storage_prefix");

                b.Property<long>("UpdatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("updated_utc");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Id")
                    .HasName("pk_server_profiles");

                b.HasIndex("Engine")
                    .HasDatabaseName("ix_server_profiles_engine");

                b.HasIndex("NormalizedName")
                    .IsUnique()
                    .HasDatabaseName("ux_server_profiles_normalized_name");

                b.ToTable("server_profiles");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.SettingEntity", b =>
            {
                b.Property<string>("Section")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("section");

                b.Property<string>("Document")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("document");

                b.Property<int>("SchemaVersion")
                    .HasColumnType("INTEGER")
                    .HasColumnName("schema_version");

                b.Property<long>("UpdatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("updated_utc");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Section")
                    .HasName("pk_settings");

                b.ToTable("settings");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.BackupRunDatabaseEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.BackupRunEntity", null)
                    .WithMany("Databases")
                    .HasForeignKey("RunId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired()
                    .HasConstraintName("fk_backup_run_databases_backup_runs");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.BackupRunEntity", b =>
            {
                b.Navigation("Databases");
            });
    }
}
