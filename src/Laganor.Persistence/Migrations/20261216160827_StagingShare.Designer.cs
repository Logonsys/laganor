using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

#nullable disable

namespace Laganor.Persistence.Migrations;

[DbContext(typeof(LaganorDbContext))]
[Migration("20261216160827_StagingShare")]
partial class _20261216160827_StagingShare
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "11.0.1");

        modelBuilder.Entity("Laganor.Persistence.Storage.ApiTokenEntity", b =>
            {
                b.Property<string>("Id")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("id");

                b.Property<long>("CreatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("created_utc");

                b.Property<long?>("ExpiresUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("expires_utc");

                b.Property<string>("LastUsedAddress")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("last_used_address");

                b.Property<long?>("LastUsedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("last_used_utc");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasMaxLength(100)
                    .HasColumnType("TEXT")
                    .HasColumnName("name");

                b.Property<long?>("RevokedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("revoked_utc");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("role");

                b.Property<byte[]>("TokenHash")
                    .IsRequired()
                    .HasColumnType("BLOB")
                    .HasColumnName("token_hash");

                b.Property<string>("TokenPrefix")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("TEXT")
                    .HasColumnName("token_prefix");

                b.Property<string>("UserId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("user_id");

                b.HasKey("Id")
                    .HasName("pk_api_tokens");

                b.HasIndex("TokenHash")
                    .IsUnique()
                    .HasDatabaseName("ux_api_tokens_token_hash");

                b.HasIndex("UserId")
                    .HasDatabaseName("ix_api_tokens_user_id");

                b.ToTable("api_tokens");
            });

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

        modelBuilder.Entity("Laganor.Persistence.Storage.BackupJobEntity", b =>
            {
                b.Property<string>("SourceId")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_id");

                b.Property<string>("Id")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("id");

                b.Property<long?>("AlertAfterSeconds")
                    .HasColumnType("INTEGER")
                    .HasColumnName("alert_after_seconds");

                b.Property<long>("CreatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("created_utc");

                b.Property<bool>("Enabled")
                    .HasColumnType("INTEGER")
                    .HasColumnName("enabled");

                b.Property<string>("Kind")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("kind");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("name");

                b.Property<string>("NormalizedName")
                    .IsRequired()
                    .HasMaxLength(512)
                    .HasColumnType("TEXT")
                    .HasColumnName("normalized_name");

                b.Property<int>("Parallelism")
                    .HasColumnType("INTEGER")
                    .HasColumnName("parallelism");

                b.Property<string>("Retry")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("retry");

                b.Property<string>("Rules")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("rules");

                b.Property<string>("Schedule")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("schedule");

                b.Property<string>("Scope")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("scope");

                b.Property<long?>("StopAfterSeconds")
                    .HasColumnType("INTEGER")
                    .HasColumnName("stop_after_seconds");

                b.Property<string>("Targets")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("targets");

                b.Property<string>("Unit")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasDefaultValue("database")
                    .HasColumnName("unit");

                b.Property<long>("UpdatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("updated_utc");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("SourceId", "Id")
                    .HasName("pk_backup_jobs");

                b.HasIndex("SourceId", "NormalizedName")
                    .IsUnique()
                    .HasDatabaseName("ux_backup_jobs_source_id_normalized_name");

                b.ToTable("backup_jobs");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.BackupJobStateEntity", b =>
            {
                b.Property<string>("SourceId")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_id");

                b.Property<string>("JobId")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("job_id");

                b.Property<long?>("AlertedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("alerted_utc");

                b.Property<long?>("LastScheduledUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("last_scheduled_utc");

                b.Property<string>("LastSkipReason")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("last_skip_reason");

                b.Property<long?>("LastSkippedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("last_skipped_utc");

                b.Property<long?>("LastStartedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("last_started_utc");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("SourceId", "JobId")
                    .HasName("pk_backup_job_states");

                b.ToTable("backup_job_states");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.BackupRunDatabaseEntity", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<string>("ArtifactId")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("artifact_id");

                b.Property<int>("Attempts")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasDefaultValue(1)
                    .HasColumnName("attempts");

                b.Property<string>("BackupKind")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasDefaultValue("full")
                    .HasColumnName("backup_kind");

                b.Property<string>("BackupPath")
                    .HasColumnType("TEXT")
                    .HasColumnName("backup_path");

                b.Property<string>("ChainCode")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("chain_code");

                b.Property<string>("Copies")
                    .HasColumnType("TEXT")
                    .HasColumnName("copies");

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

                b.HasIndex("ArtifactId")
                    .HasDatabaseName("ix_backup_run_databases_artifact_id");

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

                b.Property<string>("JobId")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("job_id");

                b.Property<string>("JobKind")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("job_kind");

                b.Property<string>("JobName")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("job_name");

                b.Property<string>("Outcome")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("outcome");

                b.Property<string>("RetentionError")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("retention_error");

                b.Property<string>("ServerId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("server_id");

                b.Property<string>("ServerName")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("server_name");

                b.Property<string>("StartedBy")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("started_by");

                b.Property<long>("StartedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("started_utc");

                b.Property<string>("StopReason")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("stop_reason");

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

                b.HasIndex("ServerId", "JobId", "StartedUtc")
                    .HasDatabaseName("ix_backup_runs_server_id_job_id_started_utc");

                b.ToTable("backup_runs");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.CatalogArtifactEntity", b =>
            {
                b.Property<string>("ArtifactId")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("artifact_id");

                b.Property<string>("BackupKind")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("backup_kind");

                b.Property<int?>("ChunkSize")
                    .HasColumnType("INTEGER")
                    .HasColumnName("chunk_size");

                b.Property<bool>("CopyOnly")
                    .HasColumnType("INTEGER")
                    .HasColumnName("copy_only");

                b.Property<bool>("Encrypted")
                    .HasColumnType("INTEGER")
                    .HasColumnName("encrypted");

                b.Property<string>("EngineId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("engine_id");

                b.Property<string>("EngineMetadata")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("engine_metadata");

                b.Property<long>("FinishedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("finished_utc");

                b.Property<string>("HeldBy")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("held_by");

                b.Property<long?>("HeldUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("held_utc");

                b.Property<string>("JobId")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("job_id");

                b.Property<string>("KeyId")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("key_id");

                b.Property<string>("MethodId")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("method_id");

                b.Property<string>("ParentArtifactId")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("parent_artifact_id");

                b.Property<string>("Parts")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("parts");

                b.Property<string>("PlaintextSha256")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("plaintext_sha256");

                b.Property<long>("PlaintextSize")
                    .HasColumnType("INTEGER")
                    .HasColumnName("plaintext_size");

                b.Property<string>("ProductVersion")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("product_version");

                b.Property<string>("SourceId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_id");

                b.Property<long>("StartedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("started_utc");

                b.Property<string>("Unit")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("unit");

                b.Property<string>("UnitKind")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("unit_kind");

                b.HasKey("ArtifactId")
                    .HasName("pk_catalog_artifacts");

                b.HasIndex("StartedUtc")
                    .HasDatabaseName("ix_catalog_artifacts_started_utc");

                b.HasIndex("SourceId", "JobId", "StartedUtc")
                    .HasDatabaseName("ix_catalog_artifacts_source_id_job_id_started_utc");

                b.HasIndex("SourceId", "Unit", "StartedUtc")
                    .HasDatabaseName("ix_catalog_artifacts_source_id_unit_started_utc");

                b.ToTable("catalog_artifacts");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.CatalogCopyEntity", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<string>("ArtifactId")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("artifact_id");

                b.Property<string>("CiphertextSha256")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("ciphertext_sha256");

                b.Property<long>("CiphertextSize")
                    .HasColumnType("INTEGER")
                    .HasColumnName("ciphertext_size");

                b.Property<long?>("CommittedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("committed_utc");

                b.Property<long>("CreatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("created_utc");

                b.Property<string>("DataObjectKey")
                    .HasMaxLength(1024)
                    .HasColumnType("TEXT")
                    .HasColumnName("data_object_key");

                b.Property<string>("ErrorCode")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("error_code");

                b.Property<string>("ManifestKey")
                    .IsRequired()
                    .HasMaxLength(1024)
                    .HasColumnType("TEXT")
                    .HasColumnName("manifest_key");

                b.Property<string>("Parts")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("parts");

                b.Property<long?>("RetainUntilUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("retain_until_utc");

                b.Property<string>("State")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("state");

                b.Property<long>("StateChangedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("state_changed_utc");

                b.Property<string>("TargetId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("target_id");

                b.Property<long?>("VerifiedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("verified_utc");

                b.HasKey("Id")
                    .HasName("pk_catalog_copies");

                b.HasIndex("ArtifactId", "TargetId")
                    .IsUnique()
                    .HasDatabaseName("ux_catalog_copies_artifact_id_target_id");

                b.HasIndex("TargetId", "State")
                    .HasDatabaseName("ix_catalog_copies_target_id_state");

                b.ToTable("catalog_copies");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.CheckAcknowledgementEntity", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<string>("AcknowledgedBy")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("acknowledged_by");

                b.Property<long>("AcknowledgedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("acknowledged_utc");

                b.Property<string>("Finding")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("finding");

                b.Property<string>("Kind")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("kind");

                b.Property<string>("SourceId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_id");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Id")
                    .HasName("pk_check_acknowledgements");

                b.HasIndex("SourceId", "Kind", "Finding")
                    .IsUnique()
                    .HasDatabaseName("ux_check_acknowledgements_source_id_kind_finding");

                b.ToTable("check_acknowledgements");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.DrillRunEntity", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<string>("ErrorCode")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("error_code");

                b.Property<long?>("FinishedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("finished_utc");

                b.Property<string>("Items")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("items");

                b.Property<string>("OperationId")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("operation_id");

                b.Property<string>("Outcome")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("outcome");

                b.Property<string>("Settings")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("settings");

                b.Property<string>("SourceId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_id");

                b.Property<string>("SourceName")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_name");

                b.Property<string>("StartedBy")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("started_by");

                b.Property<long>("StartedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("started_utc");

                b.Property<string>("Trigger")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("TEXT")
                    .HasColumnName("trigger");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Id")
                    .HasName("pk_drill_runs");

                b.HasIndex("Outcome")
                    .HasDatabaseName("ix_drill_runs_outcome");

                b.HasIndex("SourceId", "StartedUtc")
                    .HasDatabaseName("ix_drill_runs_source_id_started_utc");

                b.ToTable("drill_runs");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.ImportedSecretEntity", b =>
            {
                b.Property<string>("SecretName")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("secret_name");

                b.Property<long>("ImportedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("imported_utc");

                b.HasKey("SecretName")
                    .HasName("pk_imported_secrets");

                b.ToTable("imported_secrets");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.KeyEscrowEntity", b =>
            {
                b.Property<string>("KeyId")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("key_id");

                b.Property<string>("ConfirmedBy")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("confirmed_by");

                b.Property<long?>("ConfirmedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("confirmed_utc");

                b.Property<string>("ExportedBy")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("exported_by");

                b.Property<long?>("ExportedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("exported_utc");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("KeyId")
                    .HasName("pk_key_escrows");

                b.ToTable("key_escrows");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.NotificationChannelEntity", b =>
            {
                b.Property<string>("Id")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("id");

                b.Property<long>("CreatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("created_utc");

                b.Property<bool>("Enabled")
                    .HasColumnType("INTEGER")
                    .HasColumnName("enabled");

                b.Property<string>("Events")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("events");

                b.Property<string>("Kind")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("kind");

                b.Property<string>("Language")
                    .IsRequired()
                    .HasMaxLength(8)
                    .HasColumnType("TEXT")
                    .HasColumnName("language");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("name");

                b.Property<string>("NormalizedName")
                    .IsRequired()
                    .HasMaxLength(512)
                    .HasColumnType("TEXT")
                    .HasColumnName("normalized_name");

                b.Property<string>("Settings")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("settings");

                b.Property<string>("SourceIds")
                    .HasColumnType("TEXT")
                    .HasColumnName("source_ids");

                b.Property<long>("UpdatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("updated_utc");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Id")
                    .HasName("pk_notification_channels");

                b.HasIndex("NormalizedName")
                    .IsUnique()
                    .HasDatabaseName("ux_notification_channels_normalized_name");

                b.ToTable("notification_channels");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.NotificationDeliveryEntity", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<int>("Attempts")
                    .HasColumnType("INTEGER")
                    .HasColumnName("attempts");

                b.Property<string>("ChannelId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("channel_id");

                b.Property<string>("ChannelKind")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("channel_kind");

                b.Property<string>("ChannelName")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("channel_name");

                b.Property<string>("Detail")
                    .HasMaxLength(300)
                    .HasColumnType("TEXT")
                    .HasColumnName("detail");

                b.Property<string>("ErrorCode")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("error_code");

                b.Property<string>("EventKind")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("event_kind");

                b.Property<long>("FinishedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("finished_utc");

                b.Property<long>("OccurredUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("occurred_utc");

                b.Property<string>("Outcome")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("TEXT")
                    .HasColumnName("outcome");

                b.Property<string>("SourceId")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_id");

                b.HasKey("Id")
                    .HasName("pk_notification_deliveries");

                b.HasIndex("ChannelId")
                    .HasDatabaseName("ix_notification_deliveries_channel_id");

                b.ToTable("notification_deliveries");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.RecoveryCodeEntity", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<byte[]>("CodeHash")
                    .IsRequired()
                    .HasColumnType("BLOB")
                    .HasColumnName("code_hash");

                b.Property<long>("CreatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("created_utc");

                b.Property<long?>("UsedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("used_utc");

                b.Property<string>("UserId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("user_id");

                b.HasKey("Id")
                    .HasName("pk_recovery_codes");

                b.HasIndex("UserId", "CodeHash")
                    .IsUnique()
                    .HasDatabaseName("ux_recovery_codes_user_id_code_hash");

                b.ToTable("recovery_codes");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.RestoreRunEntity", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<int?>("CheckErrors")
                    .HasColumnType("INTEGER")
                    .HasColumnName("check_errors");

                b.Property<long?>("CheckMs")
                    .HasColumnType("INTEGER")
                    .HasColumnName("check_ms");

                b.Property<string>("CheckOutcome")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("check_outcome");

                b.Property<bool>("CheckRequested")
                    .HasColumnType("INTEGER")
                    .HasColumnName("check_requested");

                b.Property<string>("Condition")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("condition");

                b.Property<long?>("DatabaseBytes")
                    .HasColumnType("INTEGER")
                    .HasColumnName("database_bytes");

                b.Property<string>("DatabaseName")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("database_name");

                b.Property<long>("DownloadBytes")
                    .HasColumnType("INTEGER")
                    .HasColumnName("download_bytes");

                b.Property<long?>("DownloadMs")
                    .HasColumnType("INTEGER")
                    .HasColumnName("download_ms");

                b.Property<bool>("Drill")
                    .HasColumnType("INTEGER")
                    .HasColumnName("drill");

                b.Property<string>("EngineId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("engine_id");

                b.Property<string>("ErrorCode")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("error_code");

                b.Property<string>("ErrorDetail")
                    .HasMaxLength(2000)
                    .HasColumnType("TEXT")
                    .HasColumnName("error_detail");

                b.Property<string>("FailedPhase")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("failed_phase");

                b.Property<int?>("FailedStep")
                    .HasColumnType("INTEGER")
                    .HasColumnName("failed_step");

                b.Property<long?>("FinishedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("finished_utc");

                b.Property<bool>("LeaveRestoring")
                    .HasColumnType("INTEGER")
                    .HasColumnName("leave_restoring");

                b.Property<string>("Mode")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("mode");

                b.Property<string>("OperationId")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("operation_id");

                b.Property<string>("Outcome")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("outcome");

                b.Property<string>("Placement")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("placement");

                b.Property<long>("PlaintextBytes")
                    .HasColumnType("INTEGER")
                    .HasColumnName("plaintext_bytes");

                b.Property<string>("PointKind")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("point_kind");

                b.Property<long?>("RequestedPointUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("requested_point_utc");

                b.Property<long?>("RestoreMs")
                    .HasColumnType("INTEGER")
                    .HasColumnName("restore_ms");

                b.Property<long?>("RestoredPointUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("restored_point_utc");

                b.Property<string>("SourceId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_id");

                b.Property<string>("SourceName")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_name");

                b.Property<bool>("StagingRemoved")
                    .HasColumnType("INTEGER")
                    .HasColumnName("staging_removed");

                b.Property<string>("StartedBy")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("started_by");

                b.Property<long>("StartedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("started_utc");

                b.Property<int>("StepCount")
                    .HasColumnType("INTEGER")
                    .HasColumnName("step_count");

                b.Property<string>("Steps")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("steps");

                b.Property<bool>("StopsAtPoint")
                    .HasColumnType("INTEGER")
                    .HasColumnName("stops_at_point");

                b.Property<string>("TargetDatabase")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("target_database");

                b.Property<string>("TargetSourceId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("target_source_id");

                b.Property<string>("TargetSourceName")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("target_source_name");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Id")
                    .HasName("pk_restore_runs");

                b.HasIndex("SourceId", "StartedUtc")
                    .HasDatabaseName("ix_restore_runs_source_id_started_utc");

                b.HasIndex("TargetSourceId", "StartedUtc")
                    .HasDatabaseName("ix_restore_runs_target_source_id_started_utc");

                b.HasIndex("EngineId", "Outcome", "FinishedUtc")
                    .HasDatabaseName("ix_restore_runs_engine_id_outcome_finished_utc");

                b.ToTable("restore_runs");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.SecretReferenceEntity", b =>
            {
                b.Property<string>("SecretName")
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("secret_name");

                b.Property<string>("Field")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("field");

                b.Property<string>("Path")
                    .IsRequired()
                    .HasMaxLength(1024)
                    .HasColumnType("TEXT")
                    .HasColumnName("path");

                b.Property<string>("SourceId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_id");

                b.Property<long>("UpdatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("updated_utc");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("SecretName")
                    .HasName("pk_secret_references");

                b.HasIndex("SourceId")
                    .HasDatabaseName("ix_secret_references_source_id");

                b.ToTable("secret_references");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.SecretSourceEntity", b =>
            {
                b.Property<string>("Id")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("id");

                b.Property<long>("CreatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("created_utc");

                b.Property<bool>("Enabled")
                    .HasColumnType("INTEGER")
                    .HasColumnName("enabled");

                b.Property<string>("Kind")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("kind");

                b.Property<int>("MaxStaleHours")
                    .HasColumnType("INTEGER")
                    .HasColumnName("max_stale_hours");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("name");

                b.Property<string>("NormalizedName")
                    .IsRequired()
                    .HasMaxLength(512)
                    .HasColumnType("TEXT")
                    .HasColumnName("normalized_name");

                b.Property<int>("RefreshMinutes")
                    .HasColumnType("INTEGER")
                    .HasColumnName("refresh_minutes");

                b.Property<string>("Settings")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("settings");

                b.Property<long>("UpdatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("updated_utc");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Id")
                    .HasName("pk_secret_sources");

                b.HasIndex("NormalizedName")
                    .IsUnique()
                    .HasDatabaseName("ux_secret_sources_normalized_name");

                b.ToTable("secret_sources");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.ServerProfileEntity", b =>
            {
                b.Property<string>("Id")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("id");

                b.Property<string>("BackupWindow")
                    .HasColumnType("TEXT")
                    .HasColumnName("backup_window");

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

                b.Property<string>("DatabaseSelection")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("database_selection");

                b.Property<string>("DirectWrite")
                    .HasColumnType("TEXT")
                    .HasColumnName("direct_write");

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

                b.Property<int?>("ObjectiveMaxDataLossMinutes")
                    .HasColumnType("INTEGER")
                    .HasColumnName("objective_max_data_loss_minutes");

                b.Property<int?>("ObjectiveMaxDowntimeMinutes")
                    .HasColumnType("INTEGER")
                    .HasColumnName("objective_max_downtime_minutes");

                b.Property<long?>("PausedUntilUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("paused_until_utc");

                b.Property<string>("RestoreDrill")
                    .HasColumnType("TEXT")
                    .HasColumnName("restore_drill");

                b.Property<string>("ServerStagingDirectory")
                    .HasMaxLength(1024)
                    .HasColumnType("TEXT")
                    .HasColumnName("server_staging_directory");

                b.Property<string>("StagingDirectory")
                    .HasMaxLength(1024)
                    .HasColumnType("TEXT")
                    .HasColumnName("staging_directory");

                b.Property<string>("StagingShare")
                    .HasColumnType("TEXT")
                    .HasColumnName("staging_share");

                b.Property<string>("StoragePrefix")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("storage_prefix");

                b.Property<string>("StorageTargetIds")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasColumnType("TEXT")
                    .HasDefaultValue("[]")
                    .HasColumnName("storage_target_ids");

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

        modelBuilder.Entity("Laganor.Persistence.Storage.SessionEntity", b =>
            {
                b.Property<string>("Id")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("id");

                b.Property<long>("CreatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("created_utc");

                b.Property<long>("LastSeenUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("last_seen_utc");

                b.Property<string>("SourceAddress")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_address");

                b.Property<byte[]>("TokenHash")
                    .IsRequired()
                    .HasColumnType("BLOB")
                    .HasColumnName("token_hash");

                b.Property<string>("UserAgent")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("user_agent");

                b.Property<string>("UserId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("user_id");

                b.HasKey("Id")
                    .HasName("pk_sessions");

                b.HasIndex("TokenHash")
                    .IsUnique()
                    .HasDatabaseName("ux_sessions_token_hash");

                b.HasIndex("UserId")
                    .HasDatabaseName("ix_sessions_user_id");

                b.ToTable("sessions");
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

        modelBuilder.Entity("Laganor.Persistence.Storage.SetupStateEntity", b =>
            {
                b.Property<int>("Id")
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<bool>("AuthenticatorRequested")
                    .HasColumnType("INTEGER")
                    .HasColumnName("authenticator_requested");

                b.Property<string>("EscrowSkippedBy")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("escrow_skipped_by");

                b.Property<long?>("EscrowSkippedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("escrow_skipped_utc");

                b.Property<string>("FinishedBy")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("finished_by");

                b.Property<long?>("FinishedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("finished_utc");

                b.Property<string>("NetworkConfirmedBy")
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("network_confirmed_by");

                b.Property<long?>("NetworkConfirmedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("network_confirmed_utc");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Id")
                    .HasName("pk_setup_state");

                b.ToTable("setup_state");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.SourceCheckRunEntity", b =>
            {
                b.Property<string>("SourceId")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("source_id");

                b.Property<string>("Checks")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("checks");

                b.Property<int>("Errors")
                    .HasColumnType("INTEGER")
                    .HasColumnName("errors");

                b.Property<long>("RunUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("run_utc");

                b.Property<string>("StartedBy")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("started_by");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.Property<int>("Warnings")
                    .HasColumnType("INTEGER")
                    .HasColumnName("warnings");

                b.HasKey("SourceId")
                    .HasName("pk_source_check_runs");

                b.ToTable("source_check_runs");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.StorageTargetAcknowledgementEntity", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("INTEGER")
                    .HasColumnName("id");

                b.Property<string>("AcknowledgedBy")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("acknowledged_by");

                b.Property<long>("AcknowledgedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("acknowledged_utc");

                b.Property<string>("Finding")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("finding");

                b.Property<string>("Kind")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("kind");

                b.Property<string>("TargetId")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("target_id");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Id")
                    .HasName("pk_storage_target_acknowledgements");

                b.HasIndex("TargetId", "Kind", "Finding")
                    .IsUnique()
                    .HasDatabaseName("ux_storage_target_acknowledgements_target_id_kind_finding");

                b.ToTable("storage_target_acknowledgements");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.StorageTargetEntity", b =>
            {
                b.Property<string>("Id")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("id");

                b.Property<long?>("BandwidthLimitBytesPerSecond")
                    .HasColumnType("INTEGER")
                    .HasColumnName("bandwidth_limit_bytes_per_second");

                b.Property<string>("BandwidthWindow")
                    .HasColumnType("TEXT")
                    .HasColumnName("bandwidth_window");

                b.Property<long>("CreatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("created_utc");

                b.Property<bool>("Enabled")
                    .HasColumnType("INTEGER")
                    .HasColumnName("enabled");

                b.Property<string>("Kind")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("kind");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("name");

                b.Property<string>("NormalizedName")
                    .IsRequired()
                    .HasMaxLength(512)
                    .HasColumnType("TEXT")
                    .HasColumnName("normalized_name");

                b.Property<string>("Retention")
                    .HasColumnType("TEXT")
                    .HasColumnName("retention");

                b.Property<string>("Retry")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("retry");

                b.Property<string>("Settings")
                    .IsRequired()
                    .HasColumnType("TEXT")
                    .HasColumnName("settings");

                b.Property<long>("UpdatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("updated_utc");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Id")
                    .HasName("pk_storage_targets");

                b.HasIndex("Kind")
                    .HasDatabaseName("ix_storage_targets_kind");

                b.HasIndex("NormalizedName")
                    .IsUnique()
                    .HasDatabaseName("ux_storage_targets_normalized_name");

                b.ToTable("storage_targets");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.UserEntity", b =>
            {
                b.Property<string>("Id")
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("id");

                b.Property<bool>("ConsoleSignIn")
                    .HasColumnType("INTEGER")
                    .HasColumnName("console_sign_in");

                b.Property<long>("CreatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("created_utc");

                b.Property<string>("DisplayName")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("TEXT")
                    .HasColumnName("display_name");

                b.Property<bool>("Enabled")
                    .HasColumnType("INTEGER")
                    .HasColumnName("enabled");

                b.Property<string>("ExternalIssuer")
                    .HasMaxLength(512)
                    .HasColumnType("TEXT")
                    .HasColumnName("external_issuer");

                b.Property<string>("ExternalSubject")
                    .HasMaxLength(255)
                    .HasColumnType("TEXT")
                    .HasColumnName("external_subject");

                b.Property<int>("FailedSignInCount")
                    .HasColumnType("INTEGER")
                    .HasColumnName("failed_sign_in_count");

                b.Property<string>("Language")
                    .HasMaxLength(8)
                    .HasColumnType("TEXT")
                    .HasColumnName("language");

                b.Property<string>("LastSignInAddress")
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("last_sign_in_address");

                b.Property<long?>("LastSignInUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("last_sign_in_utc");

                b.Property<long?>("LockoutUntilUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("lockout_until_utc");

                b.Property<string>("NormalizedUserName")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("normalized_user_name");

                b.Property<bool>("PasswordChangeRequired")
                    .HasColumnType("INTEGER")
                    .HasColumnName("password_change_required");

                b.Property<long?>("PasswordChangedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("password_changed_utc");

                b.Property<string>("PasswordHash")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("TEXT")
                    .HasColumnName("password_hash");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("TEXT")
                    .HasColumnName("role");

                b.Property<long?>("SecondFactorEnabledUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("second_factor_enabled_utc");

                b.Property<long?>("SecondFactorLastStep")
                    .HasColumnType("INTEGER")
                    .HasColumnName("second_factor_last_step");

                b.Property<long>("UpdatedUtc")
                    .HasColumnType("INTEGER")
                    .HasColumnName("updated_utc");

                b.Property<string>("UserName")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("TEXT")
                    .HasColumnName("user_name");

                b.Property<long>("Version")
                    .IsConcurrencyToken()
                    .HasColumnType("INTEGER")
                    .HasColumnName("version");

                b.HasKey("Id")
                    .HasName("pk_users");

                b.HasIndex("NormalizedUserName")
                    .IsUnique()
                    .HasDatabaseName("ux_users_normalized_user_name");

                b.HasIndex("ExternalIssuer", "ExternalSubject")
                    .IsUnique()
                    .HasDatabaseName("ux_users_external_issuer_external_subject");

                b.HasIndex("Role", "Enabled")
                    .HasDatabaseName("ix_users_role_enabled");

                b.ToTable("users");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.ApiTokenEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.UserEntity", null)
                    .WithMany()
                    .HasForeignKey("UserId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired()
                    .HasConstraintName("fk_api_tokens_users");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.BackupJobEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.ServerProfileEntity", null)
                    .WithMany()
                    .HasForeignKey("SourceId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired()
                    .HasConstraintName("fk_backup_jobs_server_profiles");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.BackupJobStateEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.BackupJobEntity", null)
                    .WithMany()
                    .HasForeignKey("SourceId", "JobId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired()
                    .HasConstraintName("fk_backup_job_states_backup_jobs");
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

        modelBuilder.Entity("Laganor.Persistence.Storage.CatalogCopyEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.CatalogArtifactEntity", null)
                    .WithMany("Copies")
                    .HasForeignKey("ArtifactId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired()
                    .HasConstraintName("fk_catalog_copies_catalog_artifacts");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.CheckAcknowledgementEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.ServerProfileEntity", null)
                    .WithMany()
                    .HasForeignKey("SourceId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired()
                    .HasConstraintName("fk_check_acknowledgements_server_profiles");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.RecoveryCodeEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.UserEntity", null)
                    .WithMany()
                    .HasForeignKey("UserId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired()
                    .HasConstraintName("fk_recovery_codes_users");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.SecretReferenceEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.SecretSourceEntity", null)
                    .WithMany()
                    .HasForeignKey("SourceId")
                    .OnDelete(DeleteBehavior.Restrict)
                    .IsRequired()
                    .HasConstraintName("fk_secret_references_secret_sources");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.SessionEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.UserEntity", null)
                    .WithMany()
                    .HasForeignKey("UserId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired()
                    .HasConstraintName("fk_sessions_users");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.SourceCheckRunEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.ServerProfileEntity", null)
                    .WithMany()
                    .HasForeignKey("SourceId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired()
                    .HasConstraintName("fk_source_check_runs_server_profiles");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.StorageTargetAcknowledgementEntity", b =>
            {
                b.HasOne("Laganor.Persistence.Storage.StorageTargetEntity", null)
                    .WithMany()
                    .HasForeignKey("TargetId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired()
                    .HasConstraintName("fk_storage_target_acknowledgements_storage_targets");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.BackupRunEntity", b =>
            {
                b.Navigation("Databases");
            });

        modelBuilder.Entity("Laganor.Persistence.Storage.CatalogArtifactEntity", b =>
            {
                b.Navigation("Copies");
            });
    }
}
