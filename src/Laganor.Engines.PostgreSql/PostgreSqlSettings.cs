using Laganor.Core.Configuration;
using Laganor.Core.Engines;

namespace Laganor.Engines.PostgreSql;

public enum PostgreSqlSslMode
{
    Disable,
    Prefer,
    Require,
    VerifyCa,
    VerifyFull,
}

public enum DumpCompressionMethod
{
    None,
    Gzip,
    Lz4,
    Zstd,
}

public enum RolePasswordMode
{
    Auto,
    Include,
    Omit,
}

public enum RecoveryRuntime
{
    Local,
    Container,
}

public sealed class PostgreSqlSettings
{
    public const string RecoveryRuntimeKey = "RecoveryRuntime";
    public const string RecoveryContainerCommandKey = "RecoveryContainerCommand";
    public const string RecoveryContainerImageKey = "RecoveryContainerImage";
    public const string DefaultContainerCommand = "docker";
    public const string MajorPlaceholder = "{major}";
    public const string DefaultContainerImage = "postgres:" + MajorPlaceholder;
    public const string SslModeKey = "SslMode";
    public const string RootCertificatePathKey = "RootCertificatePath";
    public const string MaintenanceDatabaseKey = "MaintenanceDatabase";
    public const string CommandTimeoutSecondsKey = "CommandTimeoutSeconds";
    public const string ClientToolsPathKey = "ClientToolsPath";
    public const string DumpCompressionKey = "DumpCompression";
    public const string DumpCompressionLevelKey = "DumpCompressionLevel";
    public const string BackupTimeoutSecondsKey = "BackupTimeoutSeconds";
    public const string LockWaitTimeoutSecondsKey = "LockWaitTimeoutSeconds";
    public const string RolePasswordsKey = "RolePasswords";
    public const string RestoreJobsKey = "RestoreJobs";
    public const string RestoreNoOwnerKey = "RestoreNoOwner";
    public const string RestoreNoPrivilegesKey = "RestoreNoPrivileges";
    public const string RestoreExitOnErrorKey = "RestoreExitOnError";
    public const string BackupGlobalsKey = "BackupGlobals";

    public const int DefaultPort = 5432;
    public const string DefaultMaintenanceDatabase = "postgres";
    public const int DefaultCommandTimeoutSeconds = 300;
    public const int DefaultBackupTimeoutSeconds = 12 * 60 * 60;
    public const int DefaultCompressionLevel = -1;
    public const int MaxRestoreJobs = 64;

    public static IReadOnlyList<SettingDescriptor> Descriptors { get; } =
    [
        new(SslModeKey, SettingType.Choice) { Default = "prefer", AllowedValues = ["disable", "prefer", "require", "verify-ca", "verify-full"] },
        new(RootCertificatePathKey, SettingType.Path),
        new(MaintenanceDatabaseKey, SettingType.Text) { Default = DefaultMaintenanceDatabase },
        new(CommandTimeoutSecondsKey, SettingType.WholeNumber) { Default = "300", Minimum = 0, Maximum = int.MaxValue },
        new(ClientToolsPathKey, SettingType.Path),
        new(DumpCompressionKey, SettingType.Choice) { Default = "gzip", AllowedValues = ["none", "gzip", "lz4", "zstd"] },
        new(DumpCompressionLevelKey, SettingType.WholeNumber) { Default = "-1", Minimum = -1, Maximum = 22 },
        new(BackupTimeoutSecondsKey, SettingType.WholeNumber) { Default = "43200", Minimum = 0, Maximum = int.MaxValue },
        new(LockWaitTimeoutSecondsKey, SettingType.WholeNumber) { Default = "0", Minimum = 0, Maximum = int.MaxValue },
        new(RolePasswordsKey, SettingType.Choice) { Default = "auto", AllowedValues = ["auto", "include", "omit"] },
        new(RestoreJobsKey, SettingType.WholeNumber) { Default = "1", Minimum = 1, Maximum = MaxRestoreJobs, RestoreOption = true },
        new(RestoreNoOwnerKey, SettingType.Boolean) { Default = "false", RestoreOption = true },
        new(RestoreNoPrivilegesKey, SettingType.Boolean) { Default = "false", RestoreOption = true },
        new(RestoreExitOnErrorKey, SettingType.Boolean) { Default = "true", RestoreOption = true },
        new(BackupGlobalsKey, SettingType.Boolean) { Default = "true" },
        new(RecoveryRuntimeKey, SettingType.Choice) { Default = "local", AllowedValues = ["local", "container"] },
        new(RecoveryContainerCommandKey, SettingType.Text) { Default = DefaultContainerCommand },
        new(RecoveryContainerImageKey, SettingType.Text) { Default = DefaultContainerImage },
    ];

    public PostgreSqlSslMode SslMode { get; set; } = PostgreSqlSslMode.Prefer;

    public string? RootCertificatePath { get; set; }

    public string MaintenanceDatabase { get; set; } = DefaultMaintenanceDatabase;

    public int CommandTimeoutSeconds { get; set; } = DefaultCommandTimeoutSeconds;

    public IReadOnlyList<string> ClientToolsPaths { get; set; } = [];

    public DumpCompressionMethod DumpCompression { get; set; } = DumpCompressionMethod.Gzip;

    public int DumpCompressionLevel { get; set; } = DefaultCompressionLevel;

    public int BackupTimeoutSeconds { get; set; } = DefaultBackupTimeoutSeconds;

    public int LockWaitTimeoutSeconds { get; set; }

    public RolePasswordMode RolePasswords { get; set; } = RolePasswordMode.Auto;

    public int RestoreJobs { get; set; } = 1;

    public bool RestoreNoOwner { get; set; }

    public bool RestoreNoPrivileges { get; set; }

    public bool RestoreExitOnError { get; set; } = true;

    public bool BackupGlobals { get; set; } = true;

    public RecoveryRuntime RecoveryRuntime { get; set; } = RecoveryRuntime.Local;

    public string RecoveryContainerCommand { get; set; } = DefaultContainerCommand;

    public string RecoveryContainerImage { get; set; } = DefaultContainerImage;

    public string ContainerImageFor(int major) => RecoveryContainerImage.Replace(MajorPlaceholder, major.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    public bool VerifiesServerCertificate => SslMode is PostgreSqlSslMode.VerifyCa or PostgreSqlSslMode.VerifyFull;

    public static PostgreSqlSettings From(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);

        var values = server.EngineSettings;
        return new PostgreSqlSettings
        {
            SslMode = ParseSslMode(EngineSettingValues.GetString(values, SslModeKey)),
            RootCertificatePath = EngineSettingValues.GetString(values, RootCertificatePathKey),
            MaintenanceDatabase = EngineSettingValues.GetString(values, MaintenanceDatabaseKey) ?? DefaultMaintenanceDatabase,
            CommandTimeoutSeconds = EngineSettingValues.GetInt32(values, CommandTimeoutSecondsKey, DefaultCommandTimeoutSeconds, 0, int.MaxValue),
            ClientToolsPaths = SplitPaths(EngineSettingValues.GetString(values, ClientToolsPathKey)),
            DumpCompression = ParseCompression(EngineSettingValues.GetString(values, DumpCompressionKey)),
            DumpCompressionLevel = EngineSettingValues.GetInt32(values, DumpCompressionLevelKey, DefaultCompressionLevel, -1, 22),
            BackupTimeoutSeconds = EngineSettingValues.GetInt32(values, BackupTimeoutSecondsKey, DefaultBackupTimeoutSeconds, 0, int.MaxValue),
            LockWaitTimeoutSeconds = EngineSettingValues.GetInt32(values, LockWaitTimeoutSecondsKey, 0, 0, int.MaxValue),
            RolePasswords = ParseRolePasswords(EngineSettingValues.GetString(values, RolePasswordsKey)),
            RestoreJobs = EngineSettingValues.GetInt32(values, RestoreJobsKey, 1, 1, MaxRestoreJobs),
            RestoreNoOwner = EngineSettingValues.GetBoolean(values, RestoreNoOwnerKey, false),
            RestoreNoPrivileges = EngineSettingValues.GetBoolean(values, RestoreNoPrivilegesKey, false),
            RestoreExitOnError = EngineSettingValues.GetBoolean(values, RestoreExitOnErrorKey, true),
            BackupGlobals = EngineSettingValues.GetBoolean(values, BackupGlobalsKey, true),
            RecoveryRuntime = ParseRuntime(EngineSettingValues.GetString(values, RecoveryRuntimeKey)),
            RecoveryContainerCommand = EngineSettingValues.GetString(values, RecoveryContainerCommandKey) ?? DefaultContainerCommand,
            RecoveryContainerImage = EngineSettingValues.GetString(values, RecoveryContainerImageKey) ?? DefaultContainerImage,
        };
    }

    public Dictionary<string, string> ToDictionary()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [SslModeKey] = FormatSslMode(SslMode),
            [MaintenanceDatabaseKey] = MaintenanceDatabase,
            [CommandTimeoutSecondsKey] = EngineSettingValues.Format(CommandTimeoutSeconds),
            [DumpCompressionKey] = DumpCompression.ToString().ToLowerInvariant(),
            [DumpCompressionLevelKey] = EngineSettingValues.Format(DumpCompressionLevel),
            [BackupTimeoutSecondsKey] = EngineSettingValues.Format(BackupTimeoutSeconds),
            [LockWaitTimeoutSecondsKey] = EngineSettingValues.Format(LockWaitTimeoutSeconds),
            [RolePasswordsKey] = RolePasswords.ToString().ToLowerInvariant(),
            [RestoreJobsKey] = EngineSettingValues.Format(RestoreJobs),
            [RestoreNoOwnerKey] = EngineSettingValues.Format(RestoreNoOwner),
            [RestoreNoPrivilegesKey] = EngineSettingValues.Format(RestoreNoPrivileges),
            [RestoreExitOnErrorKey] = EngineSettingValues.Format(RestoreExitOnError),
            [BackupGlobalsKey] = EngineSettingValues.Format(BackupGlobals),
            [RecoveryRuntimeKey] = RecoveryRuntime.ToString().ToLowerInvariant(),
            [RecoveryContainerCommandKey] = RecoveryContainerCommand,
            [RecoveryContainerImageKey] = RecoveryContainerImage,
        };
        if (!string.IsNullOrWhiteSpace(RootCertificatePath))
        {
            values[RootCertificatePathKey] = RootCertificatePath;
        }

        if (ClientToolsPaths.Count > 0)
        {
            values[ClientToolsPathKey] = string.Join(Path.PathSeparator, ClientToolsPaths);
        }

        return values;
    }

    public void ApplyTo(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        server.Engine = PostgreSqlEngine.EngineId;
        server.EngineSettings.Remove(RootCertificatePathKey);
        server.EngineSettings.Remove(ClientToolsPathKey);
        foreach (var (key, value) in ToDictionary())
        {
            server.EngineSettings[key] = value;
        }
    }

    public static string FormatSslMode(PostgreSqlSslMode mode) => mode switch
    {
        PostgreSqlSslMode.Disable => "disable",
        PostgreSqlSslMode.Prefer => "prefer",
        PostgreSqlSslMode.Require => "require",
        PostgreSqlSslMode.VerifyCa => "verify-ca",
        _ => "verify-full",
    };

    private static PostgreSqlSslMode ParseSslMode(string? raw) => raw?.ToLowerInvariant() switch
    {
        null => PostgreSqlSslMode.Prefer,
        "disable" => PostgreSqlSslMode.Disable,
        "prefer" => PostgreSqlSslMode.Prefer,
        "require" => PostgreSqlSslMode.Require,
        "verify-ca" => PostgreSqlSslMode.VerifyCa,
        "verify-full" => PostgreSqlSslMode.VerifyFull,
        _ => throw Invalid(SslModeKey, raw, "disable, prefer, require, verify-ca or verify-full"),
    };

    private static DumpCompressionMethod ParseCompression(string? raw) => raw?.ToLowerInvariant() switch
    {
        null => DumpCompressionMethod.Gzip,
        "none" => DumpCompressionMethod.None,
        "gzip" => DumpCompressionMethod.Gzip,
        "lz4" => DumpCompressionMethod.Lz4,
        "zstd" => DumpCompressionMethod.Zstd,
        _ => throw Invalid(DumpCompressionKey, raw, "none, gzip, lz4 or zstd"),
    };

    private static RolePasswordMode ParseRolePasswords(string? raw) => raw?.ToLowerInvariant() switch
    {
        null => RolePasswordMode.Auto,
        "auto" => RolePasswordMode.Auto,
        "include" => RolePasswordMode.Include,
        "omit" => RolePasswordMode.Omit,
        _ => throw Invalid(RolePasswordsKey, raw, "auto, include or omit"),
    };

    private static RecoveryRuntime ParseRuntime(string? raw) => raw?.ToLowerInvariant() switch
    {
        null => RecoveryRuntime.Local,
        "local" => RecoveryRuntime.Local,
        "container" => RecoveryRuntime.Container,
        _ => throw Invalid(RecoveryRuntimeKey, raw, "local or container"),
    };

    private static List<string> SplitPaths(string? raw)
        => raw is null
            ? []
            : [.. raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static EngineOperationException Invalid(string key, string raw, string expected)
        => new(EngineErrorCodes.InvalidSetting, $"Engine setting '{key}' has the value '{raw}', but {expected} is required.");
}
