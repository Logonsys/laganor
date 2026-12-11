using System.Globalization;
using System.Reflection;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Restore;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Laganor.Engines.PostgreSql.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.PostgreSql.Tests;

public sealed class EngineTests
{
    private static readonly Type[] _services =
    [
        typeof(PostgreSqlConnectionFactory),
        typeof(IToolProcessRunner),
        typeof(IClientToolLocator),
        typeof(IPostgreSqlCatalog),
        typeof(IPostgreSqlBackup),
        typeof(PostgreSqlProvisioner),
        typeof(PostgreSqlPreflight),
        typeof(IDatabaseEngine),
    ];

    [Fact]
    public void CapabilitiesDeclareLogicalDatabaseBackupsAndPhysicalBackupsOfTheWholeCluster()
    {
        var capabilities = PostgreSqlEngine.PostgreSqlCapabilities;

        Assert.Equal(
            [
                (BackupKind.Full, BackupUnit.Database, ".dump"),
                (BackupKind.Full, BackupUnit.Globals, ".globals.sql"),
                (BackupKind.Full, BackupUnit.Instance, ".pgbase.tar"),
                (BackupKind.Log, BackupUnit.Instance, ".wal.tar"),
            ],
            capabilities.BackupMethods.Select(m => (m.Kind, m.Unit, m.ArtifactExtension)));
        Assert.False(capabilities.RequiresSharedStaging);
        Assert.True(capabilities.SupportsNativeVerify);
        Assert.True(capabilities.SupportsProvisioning);
        Assert.False(capabilities.Supports(BackupKind.Differential, BackupUnit.Database));
        Assert.False(capabilities.Supports(BackupKind.Log, BackupUnit.Database));
        Assert.True(capabilities.Supports(BackupKind.Log, BackupUnit.Instance));
        Assert.True(capabilities.Supports(BackupKind.Full, BackupUnit.Instance));
        Assert.All(capabilities.ArtifactExtensions, e => Assert.True(BackupFileName.IsValidExtension(e)));
        Assert.Equal(PostgreSqlErrorCodes.DifferentialNotSupported, capabilities.UnsupportedReason(BackupKind.Differential));
        Assert.Null(capabilities.UnsupportedReason(BackupKind.Log));
        Assert.Null(capabilities.UnsupportedReason(BackupKind.Full));
        Assert.False(capabilities.SupportsCopyOnly);
        Assert.True(PostgreSqlEngineRestore.Capabilities.PointInTime);
    }

    [Fact]
    public void TheEngineIsRegisteredAndResolvableThroughTheRegistry()
    {
        using var provider = Provider();

        var engine = provider.GetRequiredService<IDatabaseEngineRegistry>().Resolve(PostgreSqlEngine.EngineId);

        Assert.IsType<PostgreSqlEngine>(engine);
        Assert.True(DatabaseEngineRegistry.IsValidEngineId(engine.Id));
        Assert.Same(engine.Provisioner, engine.RequireProvisioner());
        Assert.Contains(".globals.sql", provider.GetRequiredService<IDatabaseEngineRegistry>().ArtifactExtensions);
    }

    [Fact]
    public void RegisteringTwiceAddsTheEngineOnceAndEveryServiceIsASingleton()
    {
        var services = new ServiceCollection().AddLaganorPostgreSqlEngine().AddLaganorPostgreSqlEngine();

        Assert.Equal(typeof(PostgreSqlEngine), Assert.Single(services, d => d.ServiceType == typeof(IDatabaseEngine)).ImplementationType);
        foreach (var type in _services)
        {
            Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == type).Lifetime);
        }
    }

    [Fact]
    public void EveryConstructorDependencyIsRegisteredOrOptional()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<IDataDirectoryHardening>(new RecordingHardening());
        services.AddLaganorCore().AddLaganorPostgreSqlEngine();

        foreach (var type in _services.Where(t => t != typeof(IClientToolLocator)))
        {
            var implementation = Assert.Single(services, d => d.ServiceType == type).ImplementationType!;
            var constructor = Assert.Single(implementation.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
            foreach (var parameter in constructor.GetParameters())
            {
                Assert.True(
                    parameter.HasDefaultValue || services.Any(d => d.ServiceType == parameter.ParameterType
                                                                   || (parameter.ParameterType.IsGenericType && d.ServiceType == parameter.ParameterType.GetGenericTypeDefinition())),
                    $"{implementation.Name} needs an unregistered {parameter.ParameterType.Name}.");
            }
        }
    }

    [Fact]
    public void EveryCodeHasEnglishAndTurkishTextWithAFix()
    {
        var english = CultureInfo.GetCultureInfo("en");
        var turkish = CultureInfo.GetCultureInfo("tr");
        foreach (var code in PostgreSqlPreflightFindings.All.Concat(PostgreSqlErrorCodes.All).Distinct(StringComparer.Ordinal))
        {
            Assert.True(Laganor.Core.Diagnostics.DiagnosticCode.IsValid(code), code);
            Assert.Equal(PostgreSqlEngine.EngineId, Laganor.Core.Diagnostics.DiagnosticCode.NamespaceOf(code));
            var en = PostgreSqlText.Describe(code, english);
            var tr = PostgreSqlText.Describe(code, turkish);
            Assert.False(string.IsNullOrWhiteSpace(en), code);
            Assert.False(string.IsNullOrWhiteSpace(tr), code);
            Assert.NotEqual(en, tr);
            Assert.False(string.IsNullOrWhiteSpace(PostgreSqlText.Fix(code, english)), code);
            Assert.False(string.IsNullOrWhiteSpace(PostgreSqlText.Fix(code, turkish)), code);
        }
    }

    [Fact]
    public async Task AGlobalsArtifactCannotBeRestoredAsADatabase()
    {
        using var temp = new TempDirectory();
        var service = new PostgreSqlBackupService(
            new PostgreSqlConnectionFactory(),
            new ClientToolLocator(new ToolProcessRunner(), new FixedEnvironment([])),
            new ToolProcessRunner(),
            new RecordingHardening(),
            TimeProvider.System,
            NullLogger<PostgreSqlBackupService>.Instance);
        var artifact = new StagedArtifact(Profiles.Server(), new StagingPathMap(temp.Path), Path.Combine(temp.Path, "@globals_20260101_000000Z.globals.sql"));

        var ex = await Assert.ThrowsAsync<RestoreException>(() => service.RestoreAsNewDatabaseAsync(artifact, "copy", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(PostgreSqlErrorCodes.GlobalsNotADatabase, ex.Failure);
        Assert.True(PostgreSqlBackupService.IsGlobalsArtifact(artifact.Path));
        Assert.False(PostgreSqlBackupService.IsGlobalsArtifact(Path.Combine(temp.Path, "app_20260101_000000Z.dump")));
    }

    [Fact]
    public async Task ABackupMethodTheEngineDoesNotDeclareIsRefused()
    {
        using var temp = new TempDirectory();
        var service = new PostgreSqlBackupService(
            new PostgreSqlConnectionFactory(),
            new ClientToolLocator(new ToolProcessRunner(), new FixedEnvironment([])),
            new ToolProcessRunner(),
            new RecordingHardening(),
            TimeProvider.System,
            NullLogger<PostgreSqlBackupService>.Instance);

        var ex = await Assert.ThrowsAsync<EngineOperationException>(() => service.BackupAsync(
            new BackupRequest
            {
                Server = Profiles.Server(),
                Database = "app",
                Method = new BackupMethod(BackupKind.Log, BackupUnit.Database, ".wal"),
                Staging = new StagingPathMap(temp.Path),
                FileName = "app.wal",
            },
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(EngineErrorCodes.CapabilityNotSupported, ex.Code);
    }

    [Fact]
    public void DumpArgumentsUseTheCustomFormatAndTheServiceFile()
    {
        var settings = new PostgreSqlSettings { LockWaitTimeoutSeconds = 30 };

        var arguments = PostgreSqlBackupService.DumpArguments("part", "zstd:3", settings);

        Assert.Equal(["--format=custom", "--no-password", "--file=part", "--compress=zstd:3", "--lock-wait-timeout=30000", "--dbname=service=laganor"], arguments);
        Assert.DoesNotContain(PostgreSqlBackupService.DumpArguments("part", null, new PostgreSqlSettings()), a => a.StartsWith("--compress", StringComparison.Ordinal));
    }

    [Fact]
    public void GlobalsArgumentsOmitRolePasswordsOnlyWhenAsked()
    {
        var settings = new PostgreSqlSettings { MaintenanceDatabase = "admin" };

        Assert.Equal(
            ["--globals-only", "--no-password", "--file=g", "--no-role-passwords", "--database=admin", "--dbname=service=laganor"],
            PostgreSqlBackupService.GlobalsArguments("g", omitRolePasswords: true, settings));
        Assert.DoesNotContain("--no-role-passwords", PostgreSqlBackupService.GlobalsArguments("g", omitRolePasswords: false, settings));
    }

    [Fact]
    public void RestoreArgumentsFollowTheOptions()
    {
        Assert.Equal(
            ["--dbname=service=laganor", "--no-password", "--verbose", "--jobs=4", "--no-owner", "--no-privileges", "--exit-on-error", "f.dump"],
            PostgreSqlBackupService.RestoreArguments("f.dump", new PostgreSqlRestoreOptions { Jobs = 4, NoOwner = true, NoPrivileges = true }));
        Assert.Equal(
            ["--dbname=service=laganor", "--no-password", "--verbose", "f.dump"],
            PostgreSqlBackupService.RestoreArguments("f.dump", new PostgreSqlRestoreOptions { ExitOnError = false }));
    }

    [Theory]
    [InlineData(false, DumpCompressionMethod.Gzip, -1, 19, "0")]
    [InlineData(true, DumpCompressionMethod.None, -1, 19, "0")]
    [InlineData(true, DumpCompressionMethod.Gzip, -1, 13, null)]
    [InlineData(true, DumpCompressionMethod.Gzip, 9, 13, "9")]
    [InlineData(true, DumpCompressionMethod.Zstd, -1, 16, "zstd")]
    [InlineData(true, DumpCompressionMethod.Zstd, 19, 17, "zstd:19")]
    [InlineData(true, DumpCompressionMethod.Lz4, 3, 19, "lz4:3")]
    public void CompressionFollowsTheRequestAndTheSettings(bool compress, DumpCompressionMethod method, int level, int toolMajor, string? expected)
        => Assert.Equal(
            expected,
            PostgreSqlBackupService.CompressionArgument(compress, new PostgreSqlSettings { DumpCompression = method, DumpCompressionLevel = level }, toolMajor));

    [Fact]
    public void ModernCompressionNeedsPgDump16AndValidLevels()
    {
        Assert.Equal(
            PostgreSqlErrorCodes.CompressionUnsupported,
            Assert.Throws<EngineOperationException>(() => PostgreSqlBackupService.CompressionArgument(
                true, new PostgreSqlSettings { DumpCompression = DumpCompressionMethod.Zstd }, 15)).Code);
        Assert.Equal(
            EngineErrorCodes.InvalidSetting,
            Assert.Throws<EngineOperationException>(() => PostgreSqlBackupService.CompressionArgument(
                true, new PostgreSqlSettings { DumpCompression = DumpCompressionMethod.Gzip, DumpCompressionLevel = 12 }, 19)).Code);
        Assert.Equal(
            EngineErrorCodes.InvalidSetting,
            Assert.Throws<EngineOperationException>(() => PostgreSqlBackupService.CompressionArgument(
                true, new PostgreSqlSettings { DumpCompression = DumpCompressionMethod.Lz4, DumpCompressionLevel = 13 }, 19)).Code);
    }

    [Theory]
    [InlineData("pg_restore: creating TABLE \"public.t\"", true)]
    [InlineData("pg_restore: processing data for table \"public.t\"", true)]
    [InlineData("pg_restore: executing SEQUENCE SET s", true)]
    [InlineData("pg_restore: connecting to database for restore", false)]
    [InlineData("pg_restore: error: could not execute query", false)]
    public void RestoreProgressCountsCreatedAndProcessedItems(string line, bool counted)
        => Assert.Equal(counted, PostgreSqlBackupService.IsProgressLine(line));

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(new AppPaths(Path.GetTempPath()));
        services.AddSingleton<ISecretStore>(new InMemorySecretStore());
        services.AddSingleton<IDataDirectoryHardening>(new RecordingHardening());
        services.AddLaganorCore();
        services.AddLaganorPostgreSqlEngine();
        return services.BuildServiceProvider();
    }
}
