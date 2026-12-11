using Laganor.Core.Configuration;
using Laganor.Core.Engines;

namespace Laganor.Engines.SqlServer;

public sealed class SqlServerSettings
{
    public const string IntegratedSecurityKey = "IntegratedSecurity";
    public const string EncryptKey = "Encrypt";
    public const string TrustServerCertificateKey = "TrustServerCertificate";
    public const string CommandTimeoutSecondsKey = "CommandTimeoutSeconds";
    public const string ChecksumKey = "Checksum";
    public const string CopyOnlyKey = "CopyOnly";
    public const string FollowBackupPreferenceKey = "FollowBackupPreference";

    public const int DefaultCommandTimeoutSeconds = 1800;

    public static IReadOnlyList<SettingDescriptor> Descriptors { get; } =
    [
        new(IntegratedSecurityKey, SettingType.Boolean) { Default = "true" },
        new(EncryptKey, SettingType.Boolean) { Default = "true" },
        new(TrustServerCertificateKey, SettingType.Boolean) { Default = "false" },
        new(CommandTimeoutSecondsKey, SettingType.WholeNumber) { Default = "1800", Minimum = 0, Maximum = int.MaxValue },
        new(ChecksumKey, SettingType.Boolean) { Default = "true" },
        new(CopyOnlyKey, SettingType.Boolean) { Default = "true" },
        new(FollowBackupPreferenceKey, SettingType.Boolean) { Default = "true" },
    ];

    public bool IntegratedSecurity { get; set; } = true;

    public bool Encrypt { get; set; } = true;

    public bool TrustServerCertificate { get; set; }

    public int CommandTimeoutSeconds { get; set; } = DefaultCommandTimeoutSeconds;

    public bool Checksum { get; set; } = true;

    public bool CopyOnly { get; set; } = true;

    public bool FollowBackupPreference { get; set; } = true;

    public static SqlServerSettings From(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);

        var values = server.EngineSettings;
        return new SqlServerSettings
        {
            IntegratedSecurity = EngineSettingValues.GetBoolean(values, IntegratedSecurityKey, true),
            Encrypt = EngineSettingValues.GetBoolean(values, EncryptKey, true),
            TrustServerCertificate = EngineSettingValues.GetBoolean(values, TrustServerCertificateKey, false),
            CommandTimeoutSeconds = EngineSettingValues.GetInt32(
                values, CommandTimeoutSecondsKey, DefaultCommandTimeoutSeconds, 0, int.MaxValue),
            Checksum = EngineSettingValues.GetBoolean(values, ChecksumKey, true),
            CopyOnly = EngineSettingValues.GetBoolean(values, CopyOnlyKey, true),
            FollowBackupPreference = EngineSettingValues.GetBoolean(values, FollowBackupPreferenceKey, true),
        };
    }

    public Dictionary<string, string> ToDictionary() => new(StringComparer.OrdinalIgnoreCase)
    {
        [IntegratedSecurityKey] = EngineSettingValues.Format(IntegratedSecurity),
        [EncryptKey] = EngineSettingValues.Format(Encrypt),
        [TrustServerCertificateKey] = EngineSettingValues.Format(TrustServerCertificate),
        [CommandTimeoutSecondsKey] = EngineSettingValues.Format(CommandTimeoutSeconds),
        [ChecksumKey] = EngineSettingValues.Format(Checksum),
        [CopyOnlyKey] = EngineSettingValues.Format(CopyOnly),
        [FollowBackupPreferenceKey] = EngineSettingValues.Format(FollowBackupPreference),
    };

    public void ApplyTo(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        server.Engine = SqlServerEngine.EngineId;
        foreach (var (key, value) in ToDictionary())
        {
            server.EngineSettings[key] = value;
        }
    }
}
