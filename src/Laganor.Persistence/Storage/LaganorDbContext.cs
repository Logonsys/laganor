using System.Text;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Storage;

public sealed class LaganorDbContext : DbContext
{
    public const string ServerProfilesTable = "server_profiles";
    public const string SettingsTable = "settings";
    public const string BackupRunsTable = "backup_runs";
    public const string BackupRunDatabasesTable = "backup_run_databases";
    public const string AuditLogTable = "audit_log";
    public const string UsersTable = "users";
    public const string SessionsTable = "sessions";
    public const string ApiTokensTable = "api_tokens";
    public const string StorageTargetsTable = "storage_targets";
    public const string NotificationChannelsTable = "notification_channels";
    public const string NotificationDeliveriesTable = "notification_deliveries";
    public const string CatalogArtifactsTable = "catalog_artifacts";
    public const string CatalogCopiesTable = "catalog_copies";
    public const string KeyEscrowsTable = "key_escrows";
    public const string RecoveryCodesTable = "recovery_codes";
    public const string SetupStateTable = "setup_state";
    public const string CheckAcknowledgementsTable = "check_acknowledgements";
    public const string StorageTargetAcknowledgementsTable = "storage_target_acknowledgements";
    public const string SourceCheckRunsTable = "source_check_runs";
    public const string BackupJobsTable = "backup_jobs";
    public const string BackupJobStatesTable = "backup_job_states";
    public const string RestoreRunsTable = "restore_runs";
    public const string DrillRunsTable = "drill_runs";
    public const string ImportedSecretsTable = "imported_secrets";
    public const string SecretSourcesTable = "secret_sources";
    public const string SecretReferencesTable = "secret_references";

    public LaganorDbContext(DbContextOptions<LaganorDbContext> options)
        : base(options)
    {
    }

    internal DbSet<ServerProfileEntity> ServerProfiles => Set<ServerProfileEntity>();

    internal DbSet<SettingEntity> Settings => Set<SettingEntity>();

    internal DbSet<ImportedSecretEntity> ImportedSecrets => Set<ImportedSecretEntity>();

    internal DbSet<BackupRunEntity> BackupRuns => Set<BackupRunEntity>();

    internal DbSet<BackupRunDatabaseEntity> BackupRunDatabases => Set<BackupRunDatabaseEntity>();

    internal DbSet<AuditRecordEntity> AuditLog => Set<AuditRecordEntity>();

    internal DbSet<UserEntity> Users => Set<UserEntity>();

    internal DbSet<SessionEntity> Sessions => Set<SessionEntity>();

    internal DbSet<ApiTokenEntity> ApiTokens => Set<ApiTokenEntity>();

    internal DbSet<StorageTargetEntity> StorageTargets => Set<StorageTargetEntity>();

    internal DbSet<CatalogArtifactEntity> CatalogArtifacts => Set<CatalogArtifactEntity>();

    internal DbSet<CatalogCopyEntity> CatalogCopies => Set<CatalogCopyEntity>();

    internal DbSet<KeyEscrowEntity> KeyEscrows => Set<KeyEscrowEntity>();

    internal DbSet<RecoveryCodeEntity> RecoveryCodes => Set<RecoveryCodeEntity>();

    internal DbSet<SetupStateEntity> SetupState => Set<SetupStateEntity>();

    internal DbSet<CheckAcknowledgementEntity> CheckAcknowledgements => Set<CheckAcknowledgementEntity>();

    internal DbSet<StorageTargetAcknowledgementEntity> StorageTargetAcknowledgements => Set<StorageTargetAcknowledgementEntity>();

    internal DbSet<SourceCheckRunEntity> SourceCheckRuns => Set<SourceCheckRunEntity>();

    internal DbSet<BackupJobEntity> BackupJobs => Set<BackupJobEntity>();

    internal DbSet<BackupJobStateEntity> BackupJobStates => Set<BackupJobStateEntity>();

    internal DbSet<RestoreRunEntity> RestoreRuns => Set<RestoreRunEntity>();

    internal DbSet<DrillRunEntity> DrillRuns => Set<DrillRunEntity>();

    internal DbSet<NotificationChannelEntity> NotificationChannels => Set<NotificationChannelEntity>();

    internal DbSet<NotificationDeliveryEntity> NotificationDeliveries => Set<NotificationDeliveryEntity>();

    internal DbSet<SecretSourceEntity> SecretSources => Set<SecretSourceEntity>();

    internal DbSet<SecretReferenceEntity> SecretReferences => Set<SecretReferenceEntity>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        RejectAuditChanges();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        RejectAuditChanges();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcMillisecondsConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        ConfigureServerProfiles(modelBuilder);
        ConfigureSettings(modelBuilder);
        ConfigureRunHistory(modelBuilder);
        ConfigureAuditLog(modelBuilder);
        ConfigureIdentity(modelBuilder);
        ConfigureStorage(modelBuilder);
        ConfigureKeyEscrows(modelBuilder);
        ConfigureRestoreRuns(modelBuilder);
        ApplySnakeCaseNames(modelBuilder);
    }

    private static void ConfigureServerProfiles(ModelBuilder modelBuilder)
    {
        var profile = modelBuilder.Entity<ServerProfileEntity>();
        profile.ToTable(ServerProfilesTable);
        profile.HasKey(p => p.Id);
        profile.Property(p => p.Id).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        profile.Property(p => p.Name).HasMaxLength(ServerProfileLimits.MaxNameLength);
        profile.Property(p => p.NormalizedName).HasMaxLength(ServerProfileLimits.MaxNameLength * 2);
        profile.Property(p => p.Engine).HasMaxLength(ServerProfileLimits.MaxEngineLength);
        profile.Property(p => p.ConnectionHost).HasMaxLength(ServerProfileLimits.MaxHostLength);
        profile.Property(p => p.ConnectionUserName).HasMaxLength(ServerProfileLimits.MaxUserNameLength);
        profile.Property(p => p.ConnectionPasswordSecretName).HasMaxLength(Core.Secrets.SecretNames.MaxLength);
        profile.Property(p => p.StagingDirectory).HasMaxLength(ServerProfileLimits.MaxPathLength);
        profile.Property(p => p.ServerStagingDirectory).HasMaxLength(ServerProfileLimits.MaxPathLength);
        profile.Property(p => p.StoragePrefix).HasMaxLength(ServerProfileLimits.MaxStoragePrefixLength);
        profile.Property(p => p.StorageTargetIds).HasDefaultValue("[]");
        profile.Property(p => p.Version).IsConcurrencyToken();
        profile.HasIndex(p => p.NormalizedName).IsUnique();
        profile.HasIndex(p => p.Engine);

        var acknowledgement = modelBuilder.Entity<CheckAcknowledgementEntity>();
        acknowledgement.ToTable(CheckAcknowledgementsTable);
        acknowledgement.HasKey(a => a.Id);
        acknowledgement.Property(a => a.SourceId).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        acknowledgement.Property(a => a.Kind).HasMaxLength(Profiles.CheckAcknowledgementStore.MaxCodeLength);
        acknowledgement.Property(a => a.Finding).HasMaxLength(Profiles.CheckAcknowledgementStore.MaxCodeLength);
        acknowledgement.Property(a => a.AcknowledgedBy).HasMaxLength(AuditLimits.MaxActorLength);
        acknowledgement.Property(a => a.Version).IsConcurrencyToken();
        acknowledgement.HasIndex(a => new { a.SourceId, a.Kind, a.Finding }).IsUnique();
        acknowledgement.HasOne<ServerProfileEntity>().WithMany().HasForeignKey(a => a.SourceId).OnDelete(DeleteBehavior.Cascade);

        var checkRun = modelBuilder.Entity<SourceCheckRunEntity>();
        checkRun.ToTable(SourceCheckRunsTable);
        checkRun.HasKey(r => r.SourceId);
        checkRun.Property(r => r.SourceId).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        checkRun.Property(r => r.StartedBy).HasMaxLength(AuditLimits.MaxActorLength);
        checkRun.Property(r => r.Version).IsConcurrencyToken();
        checkRun.HasOne<ServerProfileEntity>().WithMany().HasForeignKey(r => r.SourceId).OnDelete(DeleteBehavior.Cascade);

        var job = modelBuilder.Entity<BackupJobEntity>();
        job.ToTable(BackupJobsTable);
        job.HasKey(j => new { j.SourceId, j.Id });
        job.Property(j => j.SourceId).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        job.Property(j => j.Id).HasMaxLength(Core.Jobs.BackupJob.MaxIdLength);
        job.Property(j => j.Name).HasMaxLength(Core.Jobs.BackupJob.MaxNameLength);
        job.Property(j => j.NormalizedName).HasMaxLength(Core.Jobs.BackupJob.MaxNameLength * 4);
        job.Property(j => j.Kind).HasMaxLength(32);
        job.Property(j => j.Unit).HasMaxLength(32).HasDefaultValue(Core.Catalog.ArtifactNames.DatabaseUnit);
        job.Property(j => j.Version).IsConcurrencyToken();
        job.HasIndex(j => new { j.SourceId, j.NormalizedName }).IsUnique();
        job.HasOne<ServerProfileEntity>().WithMany().HasForeignKey(j => j.SourceId).OnDelete(DeleteBehavior.Cascade);

        var state = modelBuilder.Entity<BackupJobStateEntity>();
        state.ToTable(BackupJobStatesTable);
        state.HasKey(s => new { s.SourceId, s.JobId });
        state.Property(s => s.SourceId).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        state.Property(s => s.JobId).HasMaxLength(Core.Jobs.BackupJob.MaxIdLength);
        state.Property(s => s.LastSkipReason).HasMaxLength(64);
        state.Property(s => s.Version).IsConcurrencyToken();
        state.HasOne<BackupJobEntity>().WithMany().HasForeignKey(s => new { s.SourceId, s.JobId }).OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureSettings(ModelBuilder modelBuilder)
    {
        var setting = modelBuilder.Entity<SettingEntity>();
        setting.ToTable(SettingsTable);
        setting.HasKey(s => s.Section);
        setting.Property(s => s.Section).HasMaxLength(64);
        setting.Property(s => s.Version).IsConcurrencyToken();

        var imported = modelBuilder.Entity<ImportedSecretEntity>();
        imported.ToTable(ImportedSecretsTable);
        imported.HasKey(s => s.SecretName);
        imported.Property(s => s.SecretName).HasMaxLength(Core.Secrets.SecretNames.MaxLength);

        var source = modelBuilder.Entity<SecretSourceEntity>();
        source.ToTable(SecretSourcesTable);
        source.HasKey(s => s.Id);
        source.Property(s => s.Id).HasMaxLength(Core.Secrets.External.SecretSource.MaxIdLength);
        source.Property(s => s.Name).HasMaxLength(Core.Secrets.External.SecretSource.MaxNameLength);
        source.Property(s => s.NormalizedName).HasMaxLength(Core.Secrets.External.SecretSource.MaxNameLength * 4);
        source.Property(s => s.Kind).HasMaxLength(Core.Secrets.External.SecretSource.MaxKindLength);
        source.Property(s => s.Version).IsConcurrencyToken();
        source.HasIndex(s => s.NormalizedName).IsUnique();

        var reference = modelBuilder.Entity<SecretReferenceEntity>();
        reference.ToTable(SecretReferencesTable);
        reference.HasKey(r => r.SecretName);
        reference.Property(r => r.SecretName).HasMaxLength(Core.Secrets.SecretNames.MaxLength);
        reference.Property(r => r.SourceId).HasMaxLength(Core.Secrets.External.SecretSource.MaxIdLength);
        reference.Property(r => r.Path).HasMaxLength(Core.Secrets.External.ExternalSecretReference.MaxPathLength);
        reference.Property(r => r.Field).HasMaxLength(Core.Secrets.External.ExternalSecretReference.MaxFieldLength);
        reference.Property(r => r.Version).IsConcurrencyToken();
        reference.HasIndex(r => r.SourceId);
        reference.HasOne<SecretSourceEntity>().WithMany().HasForeignKey(r => r.SourceId).OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureRunHistory(ModelBuilder modelBuilder)
    {
        var run = modelBuilder.Entity<BackupRunEntity>();
        run.ToTable(BackupRunsTable);
        run.HasKey(r => r.Id);
        run.Property(r => r.Id).ValueGeneratedOnAdd();
        run.Property(r => r.ServerId).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        run.Property(r => r.Trigger).HasMaxLength(32);
        run.Property(r => r.Outcome).HasMaxLength(32);
        run.Property(r => r.Failure).HasMaxLength(64);
        run.Property(r => r.StartedBy).HasMaxLength(AuditLimits.MaxActorLength);
        run.Property(r => r.RetentionError).HasMaxLength(128);
        run.Property(r => r.JobId).HasMaxLength(Core.Jobs.BackupJob.MaxIdLength);
        run.Property(r => r.JobName).HasMaxLength(Core.Jobs.BackupJob.MaxNameLength);
        run.Property(r => r.JobKind).HasMaxLength(32);
        run.Property(r => r.StopReason).HasMaxLength(128);
        run.HasIndex(r => new { r.ServerId, r.JobId, r.StartedUtc });
        run.HasIndex(r => new { r.StartedUtc, r.Id });
        run.HasIndex(r => new { r.ServerId, r.StartedUtc });
        run.HasIndex(r => new { r.Outcome, r.StartedUtc });
        run.HasIndex(r => new { r.Trigger, r.StartedUtc });
        run.HasMany(r => r.Databases)
            .WithOne()
            .HasForeignKey(d => d.RunId)
            .OnDelete(DeleteBehavior.Cascade);

        var database = modelBuilder.Entity<BackupRunDatabaseEntity>();
        database.ToTable(BackupRunDatabasesTable);
        database.HasKey(d => d.Id);
        database.Property(d => d.Id).ValueGeneratedOnAdd();
        database.Property(d => d.Status).HasMaxLength(32);
        database.Property(d => d.FailedPhase).HasMaxLength(32);
        database.Property(d => d.ErrorCode).HasMaxLength(128);
        database.Property(d => d.PlainSha256).HasMaxLength(64);
        database.Property(d => d.ArtifactId).HasMaxLength(CatalogLimits.MaxArtifactIdLength);
        database.Property(d => d.BackupKind).HasMaxLength(32).HasDefaultValue("full");
        database.Property(d => d.Attempts).HasDefaultValue(1);
        database.Property(d => d.ChainCode).HasMaxLength(128);
        database.HasIndex(d => d.ArtifactId);
        database.HasIndex(d => new { d.RunId, d.Ordinal }).IsUnique();
        database.HasIndex(d => new { d.DatabaseName, d.RunId });
    }

    private static void ConfigureAuditLog(ModelBuilder modelBuilder)
    {
        var audit = modelBuilder.Entity<AuditRecordEntity>();
        audit.ToTable(AuditLogTable);
        audit.HasKey(a => a.Sequence);
        audit.Property(a => a.Sequence).ValueGeneratedNever();
        audit.Property(a => a.ActorId).HasMaxLength(AuditLimits.MaxActorLength);
        audit.Property(a => a.ActorName).HasMaxLength(AuditLimits.MaxActorLength);
        audit.Property(a => a.Action).HasMaxLength(AuditLimits.MaxActionLength);
        audit.Property(a => a.TargetType).HasMaxLength(AuditLimits.MaxTargetLength);
        audit.Property(a => a.TargetId).HasMaxLength(AuditLimits.MaxTargetLength);
        audit.Property(a => a.Outcome).HasMaxLength(32);
        audit.Property(a => a.SourceAddress).HasMaxLength(AuditLimits.MaxSourceAddressLength);
        audit.HasIndex(a => a.OccurredUtc);
        audit.HasIndex(a => new { a.ActorName, a.OccurredUtc });
        audit.HasIndex(a => new { a.Action, a.OccurredUtc });
    }

    private static void ConfigureIdentity(ModelBuilder modelBuilder)
    {
        var user = modelBuilder.Entity<UserEntity>();
        user.ToTable(UsersTable);
        user.HasKey(u => u.Id);
        user.Property(u => u.Id).HasMaxLength(IdentityLimits.IdLength);
        user.Property(u => u.UserName).HasMaxLength(Core.Identity.UserNames.MaxLength);
        user.Property(u => u.NormalizedUserName).HasMaxLength(Core.Identity.UserNames.MaxLength * 4);
        user.Property(u => u.DisplayName).HasMaxLength(Core.Identity.UserNames.MaxDisplayNameLength);
        user.Property(u => u.Role).HasMaxLength(IdentityLimits.MaxRoleLength);
        user.Property(u => u.PasswordHash).HasMaxLength(IdentityLimits.MaxPasswordHashLength);
        user.Property(u => u.Language).HasMaxLength(IdentityLimits.MaxLanguageLength);
        user.Property(u => u.LastSignInAddress).HasMaxLength(IdentityLimits.MaxAddressLength);
        user.Property(u => u.Version).IsConcurrencyToken();
        user.HasIndex(u => u.NormalizedUserName).IsUnique();
        user.HasIndex(u => new { u.Role, u.Enabled });
        user.Property(u => u.ExternalIssuer).HasMaxLength(IdentityLimits.MaxExternalIssuerLength);
        user.Property(u => u.ExternalSubject).HasMaxLength(IdentityLimits.MaxExternalSubjectLength);
        user.HasIndex(u => new { u.ExternalIssuer, u.ExternalSubject }).IsUnique();

        var session = modelBuilder.Entity<SessionEntity>();
        session.ToTable(SessionsTable);
        session.HasKey(s => s.Id);
        session.Property(s => s.Id).HasMaxLength(IdentityLimits.IdLength);
        session.Property(s => s.UserId).HasMaxLength(IdentityLimits.IdLength);
        session.Property(s => s.SourceAddress).HasMaxLength(IdentityLimits.MaxAddressLength);
        session.Property(s => s.UserAgent).HasMaxLength(IdentityLimits.MaxUserAgentLength);
        session.HasIndex(s => s.TokenHash).IsUnique();
        session.HasIndex(s => s.UserId);
        session.HasOne<UserEntity>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);

        var token = modelBuilder.Entity<ApiTokenEntity>();
        token.ToTable(ApiTokensTable);
        token.HasKey(t => t.Id);
        token.Property(t => t.Id).HasMaxLength(IdentityLimits.IdLength);
        token.Property(t => t.UserId).HasMaxLength(IdentityLimits.IdLength);
        token.Property(t => t.Name).HasMaxLength(IdentityLimits.MaxTokenNameLength);
        token.Property(t => t.TokenPrefix).HasMaxLength(IdentityLimits.MaxTokenPrefixLength);
        token.Property(t => t.Role).HasMaxLength(IdentityLimits.MaxRoleLength);
        token.Property(t => t.LastUsedAddress).HasMaxLength(IdentityLimits.MaxAddressLength);
        token.HasIndex(t => t.TokenHash).IsUnique();
        token.HasIndex(t => t.UserId);
        token.HasOne<UserEntity>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);

        var recovery = modelBuilder.Entity<RecoveryCodeEntity>();
        recovery.ToTable(RecoveryCodesTable);
        recovery.HasKey(r => r.Id);
        recovery.Property(r => r.Id).ValueGeneratedOnAdd();
        recovery.Property(r => r.UserId).HasMaxLength(IdentityLimits.IdLength);
        recovery.HasIndex(r => new { r.UserId, r.CodeHash }).IsUnique();
        recovery.HasOne<UserEntity>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);

        var setup = modelBuilder.Entity<SetupStateEntity>();
        setup.ToTable(SetupStateTable);
        setup.HasKey(s => s.Id);
        setup.Property(s => s.Id).ValueGeneratedNever();
        setup.Property(s => s.EscrowSkippedBy).HasMaxLength(256);
        setup.Property(s => s.NetworkConfirmedBy).HasMaxLength(256);
        setup.Property(s => s.FinishedBy).HasMaxLength(256);
        setup.Property(s => s.Version).IsConcurrencyToken();
    }

    private static void ConfigureStorage(ModelBuilder modelBuilder)
    {
        var target = modelBuilder.Entity<StorageTargetEntity>();
        target.ToTable(StorageTargetsTable);
        target.HasKey(t => t.Id);
        target.Property(t => t.Id).HasMaxLength(Core.Storage.StorageTarget.MaxIdLength);
        target.Property(t => t.Name).HasMaxLength(Core.Storage.StorageTarget.MaxNameLength);
        target.Property(t => t.NormalizedName).HasMaxLength(Core.Storage.StorageTarget.MaxNameLength * 4);
        target.Property(t => t.Kind).HasMaxLength(Core.Storage.StorageTarget.MaxKindLength);
        target.Property(t => t.Version).IsConcurrencyToken();
        target.HasIndex(t => t.NormalizedName).IsUnique();
        target.HasIndex(t => t.Kind);

        var channel = modelBuilder.Entity<NotificationChannelEntity>();
        channel.ToTable(NotificationChannelsTable);
        channel.HasKey(c => c.Id);
        channel.Property(c => c.Id).HasMaxLength(Core.Notifications.NotificationChannel.MaxIdLength);
        channel.Property(c => c.Name).HasMaxLength(Core.Notifications.NotificationChannel.MaxNameLength);
        channel.Property(c => c.NormalizedName).HasMaxLength(Core.Notifications.NotificationChannel.MaxNameLength * 4);
        channel.Property(c => c.Kind).HasMaxLength(Core.Notifications.NotificationChannel.MaxKindLength);
        channel.Property(c => c.Language).HasMaxLength(8);
        channel.Property(c => c.Version).IsConcurrencyToken();
        channel.HasIndex(c => c.NormalizedName).IsUnique();

        var delivery = modelBuilder.Entity<NotificationDeliveryEntity>();
        delivery.ToTable(NotificationDeliveriesTable);
        delivery.HasKey(d => d.Id);
        delivery.Property(d => d.ChannelId).HasMaxLength(Core.Notifications.NotificationChannel.MaxIdLength);
        delivery.Property(d => d.ChannelName).HasMaxLength(Core.Notifications.NotificationChannel.MaxNameLength);
        delivery.Property(d => d.ChannelKind).HasMaxLength(Core.Notifications.NotificationChannel.MaxKindLength);
        delivery.Property(d => d.EventKind).HasMaxLength(64);
        delivery.Property(d => d.SourceId).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        delivery.Property(d => d.Outcome).HasMaxLength(16);
        delivery.Property(d => d.ErrorCode).HasMaxLength(128);
        delivery.Property(d => d.Detail).HasMaxLength(Notifications.NotificationDeliveryStore.MaxDetailLength);
        delivery.HasIndex(d => d.ChannelId);

        var acknowledgement = modelBuilder.Entity<StorageTargetAcknowledgementEntity>();
        acknowledgement.ToTable(StorageTargetAcknowledgementsTable);
        acknowledgement.HasKey(a => a.Id);
        acknowledgement.Property(a => a.TargetId).HasMaxLength(Core.Storage.StorageTarget.MaxIdLength);
        acknowledgement.Property(a => a.Kind).HasMaxLength(Profiles.CheckAcknowledgementStore.MaxCodeLength);
        acknowledgement.Property(a => a.Finding).HasMaxLength(Profiles.CheckAcknowledgementStore.MaxCodeLength);
        acknowledgement.Property(a => a.AcknowledgedBy).HasMaxLength(AuditLimits.MaxActorLength);
        acknowledgement.Property(a => a.Version).IsConcurrencyToken();
        acknowledgement.HasIndex(a => new { a.TargetId, a.Kind, a.Finding }).IsUnique();
        acknowledgement.HasOne<StorageTargetEntity>().WithMany().HasForeignKey(a => a.TargetId).OnDelete(DeleteBehavior.Cascade);

        var artifact = modelBuilder.Entity<CatalogArtifactEntity>();
        artifact.ToTable(CatalogArtifactsTable);
        artifact.HasKey(a => a.ArtifactId);
        artifact.Property(a => a.ArtifactId).HasMaxLength(CatalogLimits.MaxArtifactIdLength);
        artifact.Property(a => a.SourceId).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        artifact.Property(a => a.EngineId).HasMaxLength(ServerProfileLimits.MaxEngineLength);
        artifact.Property(a => a.UnitKind).HasMaxLength(32);
        artifact.Property(a => a.BackupKind).HasMaxLength(32);
        artifact.Property(a => a.MethodId).HasMaxLength(64);
        artifact.Property(a => a.PlaintextSha256).HasMaxLength(64);
        artifact.Property(a => a.KeyId).HasMaxLength(64);
        artifact.Property(a => a.ProductVersion).HasMaxLength(64);
        artifact.Property(a => a.ParentArtifactId).HasMaxLength(CatalogLimits.MaxArtifactIdLength);
        artifact.Property(a => a.JobId).HasMaxLength(Core.Jobs.BackupJob.MaxIdLength);
        artifact.Property(a => a.HeldBy).HasMaxLength(128);
        artifact.HasIndex(a => new { a.SourceId, a.JobId, a.StartedUtc });
        artifact.HasIndex(a => new { a.SourceId, a.Unit, a.StartedUtc });
        artifact.HasIndex(a => a.StartedUtc);
        artifact.HasMany(a => a.Copies)
            .WithOne()
            .HasForeignKey(c => c.ArtifactId)
            .OnDelete(DeleteBehavior.Cascade);

        var copy = modelBuilder.Entity<CatalogCopyEntity>();
        copy.ToTable(CatalogCopiesTable);
        copy.HasKey(c => c.Id);
        copy.Property(c => c.Id).ValueGeneratedOnAdd();
        copy.Property(c => c.ArtifactId).HasMaxLength(CatalogLimits.MaxArtifactIdLength);
        copy.Property(c => c.TargetId).HasMaxLength(Core.Storage.StorageTarget.MaxIdLength);
        copy.Property(c => c.State).HasMaxLength(32);
        copy.Property(c => c.ManifestKey).HasMaxLength(Core.Storage.StorageKey.MaxLength);
        copy.Property(c => c.DataObjectKey).HasMaxLength(Core.Storage.StorageKey.MaxLength);
        copy.Property(c => c.CiphertextSha256).HasMaxLength(64);
        copy.Property(c => c.ErrorCode).HasMaxLength(128);
        copy.HasIndex(c => new { c.ArtifactId, c.TargetId }).IsUnique();
        copy.HasIndex(c => new { c.TargetId, c.State });
    }

    private static void ConfigureKeyEscrows(ModelBuilder modelBuilder)
    {
        var escrow = modelBuilder.Entity<KeyEscrowEntity>();
        escrow.ToTable(KeyEscrowsTable);
        escrow.HasKey(e => e.KeyId);
        escrow.Property(e => e.KeyId).HasMaxLength(64);
        escrow.Property(e => e.ExportedBy).HasMaxLength(256);
        escrow.Property(e => e.ConfirmedBy).HasMaxLength(256);
        escrow.Property(e => e.Version).IsConcurrencyToken();
    }

    private static void ConfigureRestoreRuns(ModelBuilder modelBuilder)
    {
        var restore = modelBuilder.Entity<RestoreRunEntity>();
        restore.ToTable(RestoreRunsTable);
        restore.HasKey(r => r.Id);
        restore.Property(r => r.Id).ValueGeneratedOnAdd();
        restore.Property(r => r.OperationId).HasMaxLength(64);
        restore.Property(r => r.SourceId).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        restore.Property(r => r.SourceName).HasMaxLength(ServerProfileLimits.MaxNameLength);
        restore.Property(r => r.EngineId).HasMaxLength(ServerProfileLimits.MaxEngineLength);
        restore.Property(r => r.DatabaseName).HasMaxLength(256);
        restore.Property(r => r.TargetSourceId).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        restore.Property(r => r.TargetSourceName).HasMaxLength(ServerProfileLimits.MaxNameLength);
        restore.Property(r => r.TargetDatabase).HasMaxLength(256);
        restore.Property(r => r.Mode).HasMaxLength(32);
        restore.Property(r => r.PointKind).HasMaxLength(32);
        restore.Property(r => r.Placement).HasMaxLength(32);
        restore.Property(r => r.Outcome).HasMaxLength(32);
        restore.Property(r => r.FailedPhase).HasMaxLength(32);
        restore.Property(r => r.ErrorCode).HasMaxLength(128);
        restore.Property(r => r.ErrorDetail).HasMaxLength(Restores.RestoreRunStore.MaxDetailLength);
        restore.Property(r => r.Condition).HasMaxLength(64);
        restore.Property(r => r.CheckOutcome).HasMaxLength(32);
        restore.Property(r => r.StartedBy).HasMaxLength(AuditLimits.MaxActorLength);
        restore.Property(r => r.Version).IsConcurrencyToken();
        restore.HasIndex(r => new { r.SourceId, r.StartedUtc });
        restore.HasIndex(r => new { r.TargetSourceId, r.StartedUtc });
        restore.HasIndex(r => new { r.EngineId, r.Outcome, r.FinishedUtc });

        var drill = modelBuilder.Entity<DrillRunEntity>();
        drill.ToTable(DrillRunsTable);
        drill.HasKey(r => r.Id);
        drill.Property(r => r.Id).ValueGeneratedOnAdd();
        drill.Property(r => r.OperationId).HasMaxLength(64);
        drill.Property(r => r.SourceId).HasMaxLength(Core.Configuration.ServerProfile.MaxIdLength);
        drill.Property(r => r.SourceName).HasMaxLength(ServerProfileLimits.MaxNameLength);
        drill.Property(r => r.Trigger).HasMaxLength(16);
        drill.Property(r => r.StartedBy).HasMaxLength(AuditLimits.MaxActorLength);
        drill.Property(r => r.Outcome).HasMaxLength(32);
        drill.Property(r => r.ErrorCode).HasMaxLength(128);
        drill.Property(r => r.Version).IsConcurrencyToken();
        drill.HasIndex(r => new { r.SourceId, r.StartedUtc });
        drill.HasIndex(r => r.Outcome);
    }

    private static void ApplySnakeCaseNames(ModelBuilder modelBuilder)
    {
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            var table = entity.GetTableName() ?? throw new InvalidOperationException($"{entity.Name} has no table.");
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }

            entity.FindPrimaryKey()?.SetName($"pk_{table}");
            foreach (var foreignKey in entity.GetForeignKeys())
            {
                var principal = foreignKey.PrincipalEntityType.GetTableName();
                foreignKey.SetConstraintName($"fk_{table}_{principal}");
            }

            foreach (var index in entity.GetIndexes())
            {
                var columns = string.Join("_", index.Properties.Select(p => ToSnakeCase(p.Name)));
                index.SetDatabaseName($"{(index.IsUnique ? "ux" : "ix")}_{table}_{columns}");
            }
        }
    }

    internal static string ToSnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsUpper(ch))
            {
                if (i > 0 && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1]))))
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private void RejectAuditChanges()
    {
        foreach (var entry in ChangeTracker.Entries<AuditRecordEntity>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
            {
                throw new PersistenceException(
                    PersistenceErrors.AuditRecordImmutable,
                    $"Audit record {entry.Entity.Sequence} cannot be changed or deleted; the audit log is append-only.");
            }
        }
    }
}
