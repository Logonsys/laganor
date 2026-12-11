using System.Reflection;
using Laganor.Core.Configuration;
using Laganor.Core.Diagnostics;
using Laganor.Core.Engines;
using Laganor.Core.Staging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class SqlServerEngineTests
{
    private static SqlServerEngine CreateEngine()
    {
        var connections = new SqlConnectionFactory();
        var catalog = new FakeCatalog();
        var backup = new FakeBackupService();
        var preflight = new SqlServerPreflight(
            new StaticOptionsMonitor<LaganorOptions>(new LaganorOptions()), catalog, backup, new Core.AppPaths("data"));
        return new SqlServerEngine(
            catalog,
            backup,
            preflight,
            new SqlServerProvisioner(connections, NullLogger<SqlServerProvisioner>.Instance),
            new SqlServerChain(connections, NullLogger<SqlServerChain>.Instance),
            new SqlServerRestore(connections, NullLogger<SqlServerRestore>.Instance));
    }

    [Fact]
    public void CapabilitiesDescribeServerSideFullDifferentialAndLogBackups()
    {
        var capabilities = SqlServerEngine.SqlServerCapabilities;

        Assert.Equal(
            [
                new BackupMethod(BackupKind.Full, BackupUnit.Database, ".bak"),
                new BackupMethod(BackupKind.Differential, BackupUnit.Database, ".bak"),
                new BackupMethod(BackupKind.Log, BackupUnit.Database, ".trn"),
            ],
            capabilities.BackupMethods);
        Assert.True(capabilities.RequiresSharedStaging);
        Assert.True(capabilities.SupportsNativeVerify);
        Assert.True(capabilities.SupportsProvisioning);
        Assert.True(capabilities.SupportsCopyOnly);
        Assert.Empty(capabilities.UnsupportedKinds);
        Assert.Null(capabilities.UnsupportedReason(BackupKind.Log));
        Assert.Equal(SqlServerChainCodes.EligibleLog, capabilities.EligibilityCode(BackupKind.Log));
        Assert.Equal(SqlServerChainCodes.EligibleDifferential, capabilities.EligibilityCode(BackupKind.Differential));
    }

    [Fact]
    public void EngineIsAcceptedByTheRegistry()
    {
        var engine = CreateEngine();

        var registry = new DatabaseEngineRegistry([engine]);

        Assert.Same(engine, registry.Resolve(new ServerProfile { Engine = "sqlserver" }));
        Assert.Equal([SqlServerEngine.BackupExtension, SqlServerEngine.LogBackupExtension], registry.ArtifactExtensions);
        Assert.NotNull(engine.Chain);
        Assert.NotNull(engine.RequireProvisioner());
    }

    public static TheoryData<Type> CodeTypes() =>
    [
        typeof(SqlServerPreflightChecks),
        typeof(SqlServerPreflightFindings),
        typeof(SqlServerErrorCodes),
        typeof(SqlServerChainCodes),
        typeof(SqlServerAvailabilityCodes),
    ];

    [Theory]
    [MemberData(nameof(CodeTypes))]
    public void EngineCodesLiveInTheEngineNamespace(Type type)
    {
        var codes = Constants(type);

        Assert.NotEmpty(codes);
        Assert.All(codes, code =>
        {
            Assert.True(DiagnosticCode.IsValid(code), code);
            Assert.Equal(SqlServerEngine.EngineId, DiagnosticCode.NamespaceOf(code));
        });
    }

    [Theory]
    [InlineData(typeof(SqlServerPreflightArguments))]
    [InlineData(typeof(SqlServerEnvironmentDetails))]
    [InlineData(typeof(SqlServerChainMetadata))]
    public void EngineKeysArePrefixedWithTheEngineId(Type type)
        => Assert.All(Constants(type), key => Assert.StartsWith(SqlServerEngine.EngineId + ".", key, StringComparison.Ordinal));

    [Fact]
    public void EnvironmentMapsToNeutralFieldsPlusEngineDetails()
    {
        var environment = new SqlServerEnvironment
        {
            MachineName = "sql01",
            Edition = "Express Edition (64-bit)",
            EngineEdition = SqlServerEnvironment.ExpressEngineEdition,
            ProductVersion = "16.0.1",
            LoginName = "backup",
            IsSysAdmin = true,
            DefaultDomain = "CORP",
            ServiceAccount = "NT Service\\MSSQLSERVER",
        };

        var neutral = environment.ToEngineEnvironment();

        Assert.Equal("16.0.1", neutral.ProductVersion);
        Assert.Equal("Express Edition (64-bit)", neutral.Edition);
        Assert.Equal("sql01", neutral.MachineName);
        Assert.Equal("backup", neutral.LoginName);
        Assert.True(neutral.IsAdministrator);
        Assert.Equal("NT Service\\MSSQLSERVER", neutral.ServiceAccount);
        Assert.Equal("4", neutral.Details[SqlServerEnvironmentDetails.EngineEdition]);
        Assert.Equal("false", neutral.Details[SqlServerEnvironmentDetails.SupportsBackupCompression]);
        Assert.Equal("CORP", neutral.Details[SqlServerEnvironmentDetails.DefaultDomain]);
    }

    [Fact]
    public async Task BackupRejectsMethodsTheEngineDoesNotDeclare()
    {
        var service = new SqlServerBackupService(new SqlConnectionFactory(), NullLogger<SqlServerBackupService>.Instance);
        var request = new BackupRequest
        {
            Server = new ServerProfile { Id = "erp", Engine = SqlServerEngine.EngineId },
            Database = "Sales",
            Method = new BackupMethod(BackupKind.Incremental, BackupUnit.Database, ".bak"),
            Staging = new StagingPathMap(Path.GetTempPath()),
            FileName = "Sales.trn",
        };

        var ex = await Assert.ThrowsAsync<EngineOperationException>(() =>
            service.BackupAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(EngineErrorCodes.CapabilityNotSupported, ex.Code);
    }

    private static List<string> Constants(Type type)
        => [.. type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)];
}
