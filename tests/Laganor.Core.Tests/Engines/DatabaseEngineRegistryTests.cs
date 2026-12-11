using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Engines;

public sealed class DatabaseEngineRegistryTests
{
    private readonly FakeEngine _serverWrites = FakeEngine.ServerWrites();
    private readonly FakeEngine _logicalDump = FakeEngine.LogicalDump();

    private static EngineCapabilities Capabilities(string extension = ".dump", bool provisioning = false) => new()
    {
        BackupMethods = [new BackupMethod(BackupKind.Full, BackupUnit.Database, extension)],
        SupportsProvisioning = provisioning,
    };

    [Fact]
    public void ResolvesRegisteredEnginesByIdIgnoringCaseAndSpaces()
    {
        var registry = new DatabaseEngineRegistry([_serverWrites, _logicalDump]);

        Assert.Same(_serverWrites, registry.Resolve(FakeEngine.ServerWritesId));
        Assert.Same(_logicalDump, registry.Resolve(" FAKE-DUMP "));
        Assert.Same(_logicalDump, registry.Resolve(new ServerProfile { Engine = FakeEngine.LogicalDumpId }));
        Assert.True(registry.TryResolve(FakeEngine.ServerWritesId, out var engine));
        Assert.Same(_serverWrites, engine);
        Assert.Equal([FakeEngine.LogicalDumpId, FakeEngine.ServerWritesId], registry.Engines.Select(e => e.Id));
    }

    [Fact]
    public void UnknownEngineIdIsATypedFailureNamingTheRegisteredEngines()
    {
        var registry = new DatabaseEngineRegistry([_serverWrites, _logicalDump]);

        var ex = Assert.Throws<UnknownEngineException>(() => registry.Resolve("oracle"));

        Assert.Equal("oracle", ex.EngineId);
        Assert.Contains("'oracle'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("fake-dump, fake-server", ex.Message, StringComparison.Ordinal);
        Assert.False(registry.TryResolve("oracle", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingEngineIdIsATypedFailure(string? engineId)
    {
        var ex = Assert.Throws<UnknownEngineException>(() => new DatabaseEngineRegistry([]).Resolve(engineId));

        Assert.Contains("does not name a database engine", ex.Message, StringComparison.Ordinal);
        Assert.Contains("none", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateEngineIdsAreRejected()
        => Assert.Throws<ArgumentException>(() => new DatabaseEngineRegistry([FakeEngine.LogicalDump(), FakeEngine.LogicalDump()]));

    [Theory]
    [InlineData("core")]
    [InlineData("Postgres")]
    [InlineData("my sql")]
    [InlineData("-pg")]
    [InlineData("pg.sql")]
    [InlineData("")]
    public void InvalidEngineIdsAreRejected(string id)
        => Assert.Throws<ArgumentException>(() => new DatabaseEngineRegistry([new StubEngine(id, Capabilities())]));

    [Theory]
    [InlineData("postgresql")]
    [InlineData("mariadb")]
    [InlineData("my-sql-8")]
    public void ValidEngineIdsAreAccepted(string id)
        => Assert.Equal(id, Assert.Single(new DatabaseEngineRegistry([new StubEngine(id, Capabilities())]).Engines).Id);

    [Theory]
    [InlineData(BackupUnit.Database)]
    [InlineData(BackupUnit.Instance)]
    public void ALogMethodWithoutChainRulesIsRejectedForEveryUnit(BackupUnit unit)
    {
        var capabilities = new EngineCapabilities
        {
            BackupMethods = [new BackupMethod(BackupKind.Full, unit, ".dump"), new BackupMethod(BackupKind.Log, unit, ".wal")],
        };

        var ex = Assert.Throws<ArgumentException>(() => new DatabaseEngineRegistry([new StubEngine("pg", capabilities)]));
        Assert.Contains("chain rules", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dump")]
    [InlineData(".DUMP")]
    [InlineData(".dump.enc")]
    public void InvalidArtifactExtensionsAreRejected(string extension)
        => Assert.Throws<ArgumentException>(() => new DatabaseEngineRegistry([new StubEngine("pg", Capabilities(extension))]));

    [Fact]
    public void EnginesMustDeclareABackupMethod()
        => Assert.Throws<ArgumentException>(() => new DatabaseEngineRegistry(
            [new StubEngine("pg", new EngineCapabilities { BackupMethods = [] })]));

    [Fact]
    public void ProvisioningCapabilityAndProvisionerMustAgree()
    {
        Assert.Throws<ArgumentException>(() => new DatabaseEngineRegistry([new StubEngine("pg", Capabilities(provisioning: true))]));
        Assert.Throws<ArgumentException>(() => new DatabaseEngineRegistry(
            [new StubEngine("pg", Capabilities(), _serverWrites)]));
    }

    [Fact]
    public void EnginesMayShareAnArtifactExtension()
    {
        var registry = new DatabaseEngineRegistry(
            [new StubEngine("mysql", Capabilities(".sql.gz")), new StubEngine("mariadb", Capabilities(".sql.gz"))]);

        Assert.Equal([".sql.gz"], registry.ArtifactExtensions);
    }

    [Fact]
    public void ProvisioningIsRejectedWhenTheEngineDoesNotSupportIt()
    {
        var ex = Assert.Throws<EngineOperationException>(() => _logicalDump.RequireProvisioner());

        Assert.Equal(EngineErrorCodes.CapabilityNotSupported, ex.Code);
        Assert.Contains(FakeEngine.LogicalDumpId, ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, _logicalDump.UnsupportedCalls);
        Assert.Same(_serverWrites, _serverWrites.RequireProvisioner());
    }

    [Fact]
    public async Task ProvisioningGoesThroughTheEngineThatSupportsIt()
    {
        var result = await _serverWrites.RequireProvisioner().EnsureBackupLoginAsync(
            new ServerProfile { Id = "erp" },
            TransientCredential.WithPassword("admin", "pw"),
            new BackupLoginRequest("backup", false, "pw2"),
            ["Sales"],
            TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("backup", Assert.Single(_serverWrites.Provisioned).LoginName);
    }

    [Fact]
    public async Task SelectedDatabasesApplyTheProfileSelectionToTheEngineListing()
    {
        _logicalDump.Databases.AddRange([FakeEngine.User("b"), FakeEngine.User("a"), new DatabaseInfo("sys", 1, true, IsSystem: true)]);
        var server = new ServerProfile { Databases = new DatabaseSelectionOptions { Exclude = ["B"] } };

        var selected = await _logicalDump.Catalog.ListSelectedDatabasesAsync(server, TestContext.Current.CancellationToken);

        Assert.Equal(["a"], selected.Select(d => d.Name));
    }

    [Fact]
    public void CapabilitiesDescribeMethodsByKindAndUnit()
    {
        var capabilities = _logicalDump.Capabilities;

        Assert.True(capabilities.Supports(BackupKind.Full, BackupUnit.Database));
        Assert.True(capabilities.Supports(BackupKind.Full, BackupUnit.Instance));
        Assert.False(capabilities.Supports(BackupKind.Log, BackupUnit.Instance));
        Assert.False(capabilities.Supports(BackupKind.Differential, BackupUnit.Database));
        Assert.Equal(FakeEngine.ClusterArchiveExtension, capabilities.FindMethod(BackupKind.Full, BackupUnit.Instance)!.ArtifactExtension);
        Assert.Null(capabilities.FindMethod(BackupKind.Incremental, BackupUnit.Database));
        Assert.Equal([FakeEngine.LogicalDumpExtension, FakeEngine.ClusterArchiveExtension], capabilities.ArtifactExtensions);
        Assert.False(capabilities.RequiresSharedStaging);
        Assert.False(capabilities.SupportsNativeVerify);
        Assert.False(capabilities.SupportsProvisioning);
    }

    private sealed class StubEngine(string id, EngineCapabilities capabilities, IEngineProvisioner? provisioner = null) : IDatabaseEngine
    {
        private readonly FakeEngine _inner = FakeEngine.LogicalDump();

        public string Id => id;

        public EngineCapabilities Capabilities => capabilities;

        public IEngineCatalog Catalog => _inner;

        public IEngineBackup Backup => _inner;

        public IEnginePreflight Preflight => _inner;

        public IEngineProvisioner? Provisioner => provisioner;
    }
}
