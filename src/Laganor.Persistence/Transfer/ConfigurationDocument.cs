using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Jobs;
using Laganor.Core.Storage;

namespace Laganor.Persistence.Transfer;

public sealed class ConfigurationDocument
{
    public const string FormatName = "laganor-configuration";
    public const int CurrentVersion = 7;
    public const int FirstVersionWithSecretNames = 5;
    public const int FirstVersionWithSecretSources = 6;
    public const int FirstVersionWithDrills = 7;
    public const int FirstVersionWithJobs = 3;
    public const int FirstVersionWithNotificationChannels = 4;
    public const string LegacyNotificationsSection = "notifications";
    public const int MinimumVersion = 1;

    public string Format { get; set; } = FormatName;

    public int Version { get; set; } = CurrentVersion;

    public DateTimeOffset ExportedUtc { get; set; }

    public string ProductVersion { get; set; } = "";

    public List<ServerProfileDocument> Servers { get; set; } = [];

    public List<StorageTargetDocument> StorageTargets { get; set; } = [];

    public List<NotificationChannelDocument> NotificationChannels { get; set; } = [];

    public Dictionary<string, SettingsSectionDocument> Settings { get; set; } = [];

    public List<string>? SecretNames { get; set; }

    public List<SecretSourceDocument>? SecretSources { get; set; }

    public List<SecretReferenceDocument>? SecretReferences { get; set; }
}

public sealed class SecretSourceDocument
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Kind { get; set; } = "";

    public JsonObject Settings { get; set; } = [];

    public bool Enabled { get; set; } = true;

    public int RefreshMinutes { get; set; } = Core.Secrets.External.SecretSource.DefaultRefreshMinutes;

    public int MaxStaleHours { get; set; } = Core.Secrets.External.SecretSource.DefaultMaxStaleHours;

    public static SecretSourceDocument From(Core.Secrets.External.SecretSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new SecretSourceDocument
        {
            Id = source.Id,
            Name = source.Name,
            Kind = source.Kind,
            Settings = (JsonObject)source.Settings.DeepClone(),
            Enabled = source.Enabled,
            RefreshMinutes = source.RefreshMinutes,
            MaxStaleHours = source.MaxStaleHours,
        };
    }

    public Core.Secrets.External.SecretSource ToSource() => new()
    {
        Id = Id ?? "",
        Name = Name ?? "",
        Kind = Kind ?? "",
        Settings = Settings is null ? [] : (JsonObject)Settings.DeepClone(),
        Enabled = Enabled,
        RefreshMinutes = RefreshMinutes,
        MaxStaleHours = MaxStaleHours,
    };
}

public sealed class SecretReferenceDocument
{
    public string SecretName { get; set; } = "";

    public string SourceId { get; set; } = "";

    public string Path { get; set; } = "";

    public string? Field { get; set; }
}

public sealed class NotificationChannelDocument
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Kind { get; set; } = "";

    public JsonObject Settings { get; set; } = [];

    public bool Enabled { get; set; } = true;

    public string Language { get; set; } = Core.Notifications.NotificationChannel.DefaultLanguage;

    public List<string> Events { get; set; } = [];

    public List<string>? SourceIds { get; set; }

    public static NotificationChannelDocument From(Core.Notifications.NotificationChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return new NotificationChannelDocument
        {
            Id = channel.Id,
            Name = channel.Name,
            Kind = channel.Kind,
            Settings = (JsonObject)channel.Settings.DeepClone(),
            Enabled = channel.Enabled,
            Language = channel.Language,
            Events = [.. channel.Events],
            SourceIds = channel.SourceIds is null ? null : [.. channel.SourceIds],
        };
    }

    public Core.Notifications.NotificationChannel ToChannel() => new()
    {
        Id = Id ?? "",
        Name = Name ?? "",
        Kind = Kind ?? "",
        Settings = (JsonObject?)Settings?.DeepClone() ?? [],
        Enabled = Enabled,
        Language = Language ?? Core.Notifications.NotificationChannel.DefaultLanguage,
        Events = [.. Events ?? []],
        SourceIds = SourceIds is null ? null : [.. SourceIds],
    };
}

public sealed class StorageTargetDocument
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Kind { get; set; } = "";

    public JsonObject Settings { get; set; } = [];

    public bool Enabled { get; set; } = true;

    public StorageRetentionPolicy? Retention { get; set; }

    public long? BandwidthLimitBytesPerSecond { get; set; }

    public BandwidthWindow? BandwidthWindow { get; set; }

    public StorageRetryOptions Retry { get; set; } = new();

    public static StorageTargetDocument From(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new StorageTargetDocument
        {
            Id = target.Id,
            Name = target.Name,
            Kind = target.Kind,
            Settings = (JsonObject)target.Settings.DeepClone(),
            Enabled = target.Enabled,
            Retention = target.Retention?.Clone(),
            BandwidthLimitBytesPerSecond = target.BandwidthLimitBytesPerSecond,
            BandwidthWindow = target.BandwidthWindow?.Clone(),
            Retry = target.Retry.Clone(),
        };
    }

    public StorageTarget ToTarget() => new()
    {
        Id = Id ?? "",
        Name = Name ?? "",
        Kind = Kind ?? "",
        Settings = (JsonObject?)Settings?.DeepClone() ?? [],
        Enabled = Enabled,
        Retention = Retention?.Clone(),
        BandwidthLimitBytesPerSecond = BandwidthLimitBytesPerSecond,
        BandwidthWindow = BandwidthWindow?.Clone(),
        Retry = Retry?.Clone() ?? new StorageRetryOptions(),
    };
}

public sealed class SettingsSectionDocument
{
    public int SchemaVersion { get; set; }

    public JsonElement Value { get; set; }
}

public sealed class ServerProfileDocument
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public string Engine { get; set; } = "";

    public ConnectionDocument Connection { get; set; } = new();

    public SortedDictionary<string, string> EngineSettings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public DatabaseSelectionOptions Databases { get; set; } = new();

    public string? StagingDirectory { get; set; }

    public string? ServerStagingDirectory { get; set; }

    public string? StoragePrefix { get; set; }

    public string? Cron { get; set; }

    public List<string> StorageTargets { get; set; } = [];

    public List<BackupJob> Jobs { get; set; } = [];

    public BackupWindow? Window { get; set; }

    public RecoveryObjective? Objective { get; set; }

    public Core.Restore.RestoreDrillPlan? Drill { get; set; }

    public DirectWriteSettings? DirectWrite { get; set; }

    public StagingShareSettings? StagingShare { get; set; }

    public static ServerProfileDocument From(ServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new ServerProfileDocument
        {
            Id = profile.Id,
            Name = profile.Name,
            Enabled = profile.Enabled,
            Engine = profile.Engine,
            Connection = new ConnectionDocument
            {
                Host = profile.Connection.Host,
                Port = profile.Connection.Port,
                UserName = profile.Connection.UserName,
                PasswordSecretName = profile.Connection.PasswordSecretName,
                ConnectTimeoutSeconds = profile.Connection.ConnectTimeoutSeconds,
            },
            EngineSettings = new SortedDictionary<string, string>(profile.EngineSettings, StringComparer.OrdinalIgnoreCase),
            Databases = profile.Databases.Clone(),
            StagingDirectory = profile.StagingDirectory,
            ServerStagingDirectory = profile.ServerStagingDirectory,
            StoragePrefix = profile.StoragePrefix,
            StorageTargets = [.. profile.StorageTargets],
            Jobs = [.. profile.Jobs.Select(j => j.Clone())],
            Window = profile.Window?.Clone(),
            Objective = profile.Objective?.Clone(),
            Drill = profile.Drill?.Clone(),
            DirectWrite = profile.DirectWrite,
            StagingShare = profile.StagingShare,
        };
    }

    public ServerProfile ToProfile()
        => new()
        {
            Id = Id,
            Name = Name ?? "",
            Enabled = Enabled,
            Engine = Engine ?? "",
            Connection = new ConnectionOptions
            {
                Host = Connection?.Host ?? "",
                Port = Connection?.Port,
                UserName = Connection?.UserName,
                PasswordSecretName = Connection?.PasswordSecretName,
                ConnectTimeoutSeconds = Connection?.ConnectTimeoutSeconds ?? 0,
            },
            EngineSettings = new Dictionary<string, string>(EngineSettings ?? [], StringComparer.OrdinalIgnoreCase),
            Databases = Databases?.Clone() ?? new DatabaseSelectionOptions(),
            StagingDirectory = StagingDirectory,
            ServerStagingDirectory = ServerStagingDirectory,
            StoragePrefix = StoragePrefix,
            StorageTargets = StorageTargets is null ? [] : [.. StorageTargets],
            Jobs = Jobs is null ? [] : [.. Jobs.Where(j => j is not null).Select(j => j.Clone())],
            Window = Window?.Clone(),
            Objective = Objective?.Clone(),
            Drill = Drill?.Clone(),
            DirectWrite = DirectWrite,
            StagingShare = StagingShare,
        };
}

public sealed class ConnectionDocument
{
    public string Host { get; set; } = "";

    public int? Port { get; set; }

    public string? UserName { get; set; }

    public string? PasswordSecretName { get; set; }

    public int ConnectTimeoutSeconds { get; set; }
}
