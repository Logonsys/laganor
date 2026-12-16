using Laganor.Core.Configuration;
using Laganor.Core.Engines;

namespace Laganor.Engines.SqlServer;

public sealed class SqlServerEngine : IDatabaseEngine
{
    public const string EngineId = "sqlserver";
    public const string BackupExtension = ".bak";
    public const string LogBackupExtension = ".trn";

    public SqlServerEngine(
        ISqlServerCatalog catalog,
        ISqlServerBackup backup,
        SqlServerPreflight preflight,
        SqlServerProvisioner provisioner,
        SqlServerChain chain,
        SqlServerRestore restore)
    {
        Catalog = catalog;
        Backup = backup;
        Preflight = preflight;
        Provisioner = provisioner;
        Chain = chain;
        Restore = restore;
    }

    public static EngineCapabilities SqlServerCapabilities { get; } = new()
    {
        BackupMethods =
        [
            new BackupMethod(BackupKind.Full, BackupUnit.Database, BackupExtension),
            new BackupMethod(BackupKind.Differential, BackupUnit.Database, BackupExtension),
            new BackupMethod(BackupKind.Log, BackupUnit.Database, LogBackupExtension),
        ],
        RequiresSharedStaging = true,
        SupportsNativeVerify = true,
        SupportsProvisioning = true,
        SupportsCopyOnly = true,
        SupportsDirectWrite = true,
        Eligibility =
        [
            new KindEligibility(BackupKind.Differential, SqlServerChainCodes.EligibleDifferential),
            new KindEligibility(BackupKind.Log, SqlServerChainCodes.EligibleLog),
        ],
        Restore = SqlServerRestore.Capabilities,
    };

    public Laganor.Core.Chains.IEngineChain? Chain { get; }

    public Laganor.Core.Restore.IEngineRestore? Restore { get; }

    public string Id => EngineId;

    public EngineCapabilities Capabilities => SqlServerCapabilities;

    public IEngineCatalog Catalog { get; }

    public IEngineBackup Backup { get; }

    public IEnginePreflight Preflight { get; }

    public IEngineProvisioner? Provisioner { get; }

    public IReadOnlyList<SettingDescriptor> Settings => SqlServerSettings.Descriptors;

    public static EngineDescription SqlServerDescription { get; } = new()
    {
        DisplayName = "SQL Server",
        DefaultPort = 1433,
        SignInModes = [SignInMode.ServiceAccount, SignInMode.Password],
        SupportsEncryptionChoice = true,
        DatabaseDetail = SqlServerDatabaseDetails.RecoveryModel,
        PasswordSignInLabel = SqlServerDatabaseDetails.SqlLogin,
        PermissionsHint = SqlServerDatabaseDetails.Permissions,
        DisplayOrder = 10,
    };

    public EngineDescription Description => SqlServerDescription;

    public IReadOnlyDictionary<string, string> ConnectionSettings(ConnectionChoices choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [SqlServerSettings.IntegratedSecurityKey] = EngineSettingValues.Format(choices.SignIn == SignInMode.ServiceAccount),
            [SqlServerSettings.EncryptKey] = EngineSettingValues.Format(choices.Encrypt),
            [SqlServerSettings.TrustServerCertificateKey] = EngineSettingValues.Format(choices.AcceptUnverifiedCertificate),
        };
    }

    public ConnectionChoices ConnectionChoicesFrom(ServerProfile profile)
    {
        var settings = SqlServerSettings.From(profile);
        return new ConnectionChoices
        {
            SignIn = settings.IntegratedSecurity ? SignInMode.ServiceAccount : SignInMode.Password,
            Encrypt = settings.Encrypt,
            AcceptUnverifiedCertificate = settings.TrustServerCertificate,
        };
    }
}
