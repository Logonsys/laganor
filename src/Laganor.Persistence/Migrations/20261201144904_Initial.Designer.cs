using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

#nullable disable

namespace Laganor.Persistence.Migrations;

[DbContext(typeof(LaganorDbContext))]
[Migration("20261201144904_Initial")]
partial class _20261201144904_Initial
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "11.0.0");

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
    }
}
