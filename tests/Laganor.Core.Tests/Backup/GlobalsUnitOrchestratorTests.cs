using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class GlobalsUnitOrchestratorTests : IDisposable
{
    private static readonly DateTimeOffset _start = new(2026, 7, 1, 2, 0, 0, TimeSpan.Zero);

    private readonly StorageHarness _h = new();
    private readonly FakeEngine _engine = FakeEngine.WithGlobals();
    private readonly ServerProfile _server;

    public GlobalsUnitOrchestratorTests()
    {
        _h.Time.SetUtcNow(_start);
        _h.AddTarget("primary");
        _server = new ServerProfile
        {
            Id = "pg",
            Engine = FakeEngine.GlobalsId,
            StagingDirectory = Path.Combine(_h.Temp.Path, "pg"),
        };
        _h.Options.Servers.Add(_server);
        _engine.Databases.AddRange([FakeEngine.User("orders"), FakeEngine.User("catalog")]);
    }

    public void Dispose() => _h.Dispose();

    private BackupOrchestrator CreateOrchestrator() => _h.CreateOrchestrator(engines: new DatabaseEngineRegistry([_engine]));

    [Fact]
    public async Task AnEngineWithAGlobalsMethodBacksUpTheGlobalsUnitFirstWithItsOwnUnitKind()
    {
        var progress = new RecordingProgress<BackupProgress>();

        var report = await CreateOrchestrator().RunAsync(_server, progress: progress, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(report.AnyFailed);
        Assert.Equal([ArtifactNames.GlobalsUnitName, "catalog", "orders"], report.Results.Select(r => r.Database));
        var requests = _engine.Requests.ToList();
        Assert.Equal(BackupUnit.Globals, requests[0].Method.Unit);
        Assert.Equal(FakeEngine.GlobalsExtension, requests[0].Method.ArtifactExtension);
        Assert.Matches("^" + ArtifactNames.GlobalsUnitName + "_20260701_020000Z-[0-9a-f]{8}" + FakeEngine.GlobalsExtension + "$", requests[0].FileName);
        Assert.All(requests.Skip(1), r => Assert.Equal(BackupUnit.Database, r.Method.Unit));

        var globals = Assert.Single(_h.Catalog.Artifacts, a => a.Unit == ArtifactNames.GlobalsUnitName);
        Assert.Equal(ArtifactNames.GlobalsUnit, globals.UnitKind);
        Assert.All(_h.Catalog.Artifacts.Where(a => a.Unit != ArtifactNames.GlobalsUnitName), a => Assert.Equal(ArtifactNames.DatabaseUnit, a.UnitKind));
        Assert.Contains(progress.Items, p => p.Phase == BackupPhase.Queued && p.Database == ArtifactNames.GlobalsUnitName && p.Index == 1 && p.Total == 3);
    }

    [Fact]
    public async Task ExcludingTheReservedNameSkipsTheGlobalsUnit()
    {
        _server.Databases.Exclude.Add(ArtifactNames.GlobalsUnitName);

        var report = await CreateOrchestrator().RunAsync(_server, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["catalog", "orders"], report.Results.Select(r => r.Database));
        Assert.DoesNotContain(_engine.Requests, r => r.Method.Unit == BackupUnit.Globals);
    }

    [Fact]
    public async Task AnExplicitListOfDatabasesIncludesTheGlobalsUnitOnlyWhenNamed()
    {
        var orchestrator = CreateOrchestrator();

        var withoutGlobals = await orchestrator.RunAsync(_server, ["orders"], cancellationToken: TestContext.Current.CancellationToken);
        var onlyGlobals = await orchestrator.RunAsync(_server, [ArtifactNames.GlobalsUnitName], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["orders"], withoutGlobals.Results.Select(r => r.Database));
        Assert.Equal([ArtifactNames.GlobalsUnitName], onlyGlobals.Results.Select(r => r.Database));
    }

    [Fact]
    public async Task AnEngineThatDoesNotListTheGlobalsUnitGetsNoGlobalsBackup()
    {
        _engine.ListsGlobals = false;

        var report = await CreateOrchestrator().RunAsync(_server, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["catalog", "orders"], report.Results.Select(r => r.Database));
    }

    [Fact]
    public async Task ADatabaseNamedLikeTheGlobalsUnitIsBackedUpAsADatabaseBesideTheGlobals()
    {
        _engine.Databases.Add(FakeEngine.User(ArtifactNames.GlobalsUnitName));

        var report = await CreateOrchestrator().RunAsync(_server, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(report.AnyFailed);
        Assert.Equal([ArtifactNames.GlobalsUnitName, ArtifactNames.GlobalsUnitName, "catalog", "orders"], report.Results.Select(r => r.Database));
        var requests = _engine.Requests.Where(r => r.Database == ArtifactNames.GlobalsUnitName).ToList();
        Assert.Equal([BackupUnit.Globals, BackupUnit.Database], requests.Select(r => r.Method.Unit));
        Assert.Equal(
            [ArtifactNames.DatabaseUnit, ArtifactNames.GlobalsUnit],
            _h.Catalog.Artifacts.Where(a => a.Unit == ArtifactNames.GlobalsUnitName).Select(a => a.UnitKind).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task EnginesWithoutAGlobalsMethodGetNoGlobalsUnit()
    {
        var dump = FakeEngine.LogicalDump();
        dump.Databases.Add(FakeEngine.User("orders"));
        _server.Engine = dump.Id;

        var report = await _h.CreateOrchestrator(engines: new DatabaseEngineRegistry([dump]))
            .RunAsync(_server, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["orders"], report.Results.Select(r => r.Database));
    }

    [Fact]
    public async Task BytesWrittenByTheEngineAreReportedWhileBackingUp()
    {
        var progress = new RecordingProgress<BackupProgress>();

        await CreateOrchestrator().RunAsync(_server, ["orders"], progress, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(progress.Items, p => p.Phase == BackupPhase.BackingUp && p.Database == "orders" && p.TransferredBytes == FakeEngine.ReportedBytes);
    }
}
