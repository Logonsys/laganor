using Laganor.Core.Configuration;
using Laganor.Core.Engines;

namespace Laganor.Engines.PostgreSql;

public sealed class PostgreSqlEngine : IDatabaseEngine
{
    public const string EngineId = "postgresql";
    public const string DumpExtension = ".dump";
    public const string GlobalsExtension = ".globals.sql";
    public const string InstanceExtension = Physical.PhysicalNames.InstanceExtension;
    public const string WalExtension = Physical.PhysicalNames.WalExtension;

    public PostgreSqlEngine(
        IPostgreSqlCatalog catalog,
        IPostgreSqlBackup backup,
        PostgreSqlPreflight preflight,
        PostgreSqlProvisioner provisioner,
        PostgreSqlEngineRestore restore)
    {
        Catalog = catalog;
        Backup = backup;
        Preflight = preflight;
        Provisioner = provisioner;
        Restore = restore;
        Chain = backup is null ? null : new PostgreSqlChain(backup);
    }

    public static EngineCapabilities PostgreSqlCapabilities { get; } = new()
    {
        BackupMethods =
        [
            new BackupMethod(BackupKind.Full, BackupUnit.Database, DumpExtension),
            new BackupMethod(BackupKind.Full, BackupUnit.Globals, GlobalsExtension),
            new BackupMethod(BackupKind.Full, BackupUnit.Instance, InstanceExtension),
            new BackupMethod(BackupKind.Log, BackupUnit.Instance, WalExtension),
        ],
        RequiresSharedStaging = false,
        SupportsNativeVerify = true,
        SupportsProvisioning = true,
        UnsupportedKinds =
        [
            new UnsupportedBackupKind(BackupKind.Differential, PostgreSqlErrorCodes.DifferentialNotSupported),
        ],
        Restore = PostgreSqlEngineRestore.Capabilities,
    };

    public static BackupMethod DatabaseMethod => PostgreSqlCapabilities.BackupMethods[0];

    public static BackupMethod GlobalsMethod => PostgreSqlCapabilities.BackupMethods[1];

    public string Id => EngineId;

    public EngineCapabilities Capabilities => PostgreSqlCapabilities;

    public IEngineCatalog Catalog { get; }

    public IEngineBackup Backup { get; }

    public IEnginePreflight Preflight { get; }

    public IEngineProvisioner? Provisioner { get; }

    public Laganor.Core.Restore.IEngineRestore? Restore { get; }

    public Laganor.Core.Chains.IEngineChain? Chain { get; }

    public IReadOnlyList<SettingDescriptor> Settings => PostgreSqlSettings.Descriptors;

    public static EngineDescription PostgreSqlDescription { get; } = new()
    {
        DisplayName = "PostgreSQL",
        DefaultPort = PostgreSqlSettings.DefaultPort,
        SignInModes = [SignInMode.Password],
        SupportsEncryptionChoice = true,
        CertificateAuthoritySetting = PostgreSqlSettings.RootCertificatePathKey,
        DisplayOrder = 20,
    };

    public EngineDescription Description => PostgreSqlDescription;

    public IReadOnlyDictionary<string, string> ConnectionSettings(ConnectionChoices choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var mode = !choices.Encrypt
            ? PostgreSqlSslMode.Disable
            : choices.AcceptUnverifiedCertificate ? PostgreSqlSslMode.Require : PostgreSqlSslMode.VerifyFull;
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [PostgreSqlSettings.SslModeKey] = PostgreSqlSettings.FormatSslMode(mode),
        };
        if (mode == PostgreSqlSslMode.VerifyFull && !string.IsNullOrWhiteSpace(choices.CertificateAuthorityPath))
        {
            settings[PostgreSqlSettings.RootCertificatePathKey] = choices.CertificateAuthorityPath.Trim();
        }

        return settings;
    }

    public ConnectionChoices ConnectionChoicesFrom(ServerProfile profile)
    {
        var settings = PostgreSqlSettings.From(profile);
        var verified = settings.SslMode is PostgreSqlSslMode.VerifyCa or PostgreSqlSslMode.VerifyFull;
        return new ConnectionChoices
        {
            SignIn = SignInMode.Password,
            Encrypt = settings.SslMode != PostgreSqlSslMode.Disable,
            AcceptUnverifiedCertificate = settings.SslMode != PostgreSqlSslMode.Disable && !verified,
            CertificateAuthorityPath = verified ? settings.RootCertificatePath : null,
        };
    }
}
