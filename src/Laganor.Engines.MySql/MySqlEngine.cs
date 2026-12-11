using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Laganor.Engines.MySql;

public sealed class MySqlEngineServices
{
    public MySqlEngineServices(
        MySqlConnectionFactory connections,
        IClientToolLocator tools,
        ClientOptionFileFactory optionFiles,
        IOptionsMonitor<LaganorOptions> options,
        AppPaths paths,
        TimeProvider time,
        ILoggerFactory? loggerFactory = null,
        IStorageFileSystem? fileSystem = null)
    {
        Connections = connections;
        Tools = tools;
        OptionFiles = optionFiles;
        Options = options;
        Paths = paths;
        Time = time;
        LoggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        FileSystem = fileSystem;
    }

    public MySqlConnectionFactory Connections { get; }

    public IClientToolLocator Tools { get; }

    public ClientOptionFileFactory OptionFiles { get; }

    public IOptionsMonitor<LaganorOptions> Options { get; }

    public AppPaths Paths { get; }

    public TimeProvider Time { get; }

    public ILoggerFactory LoggerFactory { get; }

    public IStorageFileSystem? FileSystem { get; }
}

public abstract class MySqlFamilyEngine : IDatabaseEngine
{
    public const string DumpExtension = ".sql";

    protected MySqlFamilyEngine(EngineFlavor flavor, MySqlEngineServices services)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(services);

        Flavor = flavor;
        MySqlCatalog = new MySqlCatalog(flavor, services.Connections);
        MySqlBackup = new MySqlBackupService(
            flavor,
            MySqlCatalog,
            services.Tools,
            services.OptionFiles,
            services.Time,
            services.LoggerFactory.CreateLogger<MySqlBackupService>());
        MySqlPreflight = new MySqlPreflight(flavor, MySqlCatalog, services.Tools, services.OptionFiles, services.Options, services.Paths, services.FileSystem);
        MySqlProvisioner = new MySqlProvisioner(flavor, MySqlCatalog, services.LoggerFactory.CreateLogger<MySqlProvisioner>());
        MySqlRestore = new MySqlEngineRestore(flavor, MySqlCatalog, MySqlBackup, services.LoggerFactory.CreateLogger<MySqlEngineRestore>());
        MySqlChain = new MySqlChain(flavor, MySqlCatalog);
    }

    public static EngineCapabilities FamilyCapabilities { get; } = new()
    {
        BackupMethods =
        [
            new BackupMethod(BackupKind.Full, BackupUnit.Database, DumpExtension),
            new BackupMethod(BackupKind.Full, BackupUnit.Globals, DumpExtension),
            new BackupMethod(BackupKind.Log, BackupUnit.Database, BinaryLogNames.ArchiveExtension),
        ],
        RequiresSharedStaging = false,
        SupportsNativeVerify = true,
        SupportsProvisioning = true,
    };

    private EngineCapabilities? _capabilities;

    public EngineFlavor Flavor { get; }

    public string Id => Flavor.EngineId;

    public EngineCapabilities Capabilities => _capabilities ??= FamilyCapabilities with
    {
        UnsupportedKinds =
        [
            new UnsupportedBackupKind(BackupKind.Differential, Flavor.Code(MySqlErrorNames.DifferentialNotSupported)),
        ],
        Restore = MySqlEngineRestore.CapabilitiesFor(Flavor),
    };

    public IEngineCatalog Catalog => MySqlCatalog;

    public IEngineBackup Backup => MySqlBackup;

    public Laganor.Core.Chains.IEngineChain? Chain => MySqlChain;

    public IEnginePreflight Preflight => MySqlPreflight;

    public IEngineProvisioner? Provisioner => MySqlProvisioner;

    public Laganor.Core.Restore.IEngineRestore? Restore => MySqlRestore;

    public IReadOnlyList<SettingDescriptor> Settings => MySqlSettings.Descriptors;

    public const int DefaultPort = 3306;

    public EngineDescription Description => new()
    {
        DisplayName = Flavor.ProductName,
        DefaultPort = DefaultPort,
        SignInModes = [SignInMode.Password],
        SupportsEncryptionChoice = true,
        CertificateAuthoritySetting = MySqlSettings.TlsCaPathKey,
        CertificateAuthorityRequiredForVerification = true,
        DisplayOrder = Flavor.IsMariaDb ? 40 : 30,
    };

    public IReadOnlyDictionary<string, string> ConnectionSettings(ConnectionChoices choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var mode = !choices.Encrypt ? TlsMode.None : choices.AcceptUnverifiedCertificate ? TlsMode.Required : TlsMode.VerifyFull;
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [MySqlSettings.TlsModeKey] = MySqlSettings.Name(mode),
        };
        if (mode == TlsMode.VerifyFull && !string.IsNullOrWhiteSpace(choices.CertificateAuthorityPath))
        {
            settings[MySqlSettings.TlsCaPathKey] = choices.CertificateAuthorityPath.Trim();
        }

        return settings;
    }

    public ConnectionChoices ConnectionChoicesFrom(ServerProfile profile)
    {
        var settings = MySqlSettings.From(profile);
        var verified = settings.TlsMode is TlsMode.VerifyCa or TlsMode.VerifyFull;
        return new ConnectionChoices
        {
            SignIn = SignInMode.Password,
            Encrypt = settings.TlsMode != TlsMode.None,
            AcceptUnverifiedCertificate = settings.TlsMode != TlsMode.None && !verified,
            CertificateAuthorityPath = verified ? settings.TlsCaPath : null,
        };
    }

    public MySqlCatalog MySqlCatalog { get; }

    public MySqlBackupService MySqlBackup { get; }

    public MySqlPreflight MySqlPreflight { get; }

    public MySqlProvisioner MySqlProvisioner { get; }

    public MySqlEngineRestore MySqlRestore { get; }

    public MySqlChain MySqlChain { get; }
}

public sealed class MySqlEngine : MySqlFamilyEngine
{
    public const string EngineId = "mysql";

    public MySqlEngine(MySqlEngineServices services)
        : base(EngineFlavor.MySql, services)
    {
    }
}

public sealed class MariaDbEngine : MySqlFamilyEngine
{
    public const string EngineId = "mariadb";

    public MariaDbEngine(MySqlEngineServices services)
        : base(EngineFlavor.MariaDb, services)
    {
    }
}
