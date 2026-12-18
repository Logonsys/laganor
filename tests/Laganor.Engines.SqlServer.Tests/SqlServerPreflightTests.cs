using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Preflight;
using Laganor.Core.Engines;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class SqlServerPreflightTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeCatalog _catalog = new();
    private readonly FakeBackupService _backup = new();
    private readonly LaganorOptions _options = new();
    private readonly ServerProfile _server;

    public SqlServerPreflightTests()
    {
        _server = new ServerProfile { Id = "erp", Engine = SqlServerEngine.EngineId, StagingDirectory = Path.Combine(_temp.Path, "staging") };
        _options.Servers.Add(_server);
        _catalog.Databases.Add(FakeCatalog.Online("Sales", 64L * 1024 * 1024));
    }

    public void Dispose() => _temp.Dispose();

    private SqlServerPreflight Create(Core.Platform.IHostIdentity? identity = null)
        => new(new StaticOptionsMonitor<LaganorOptions>(_options), _catalog, _backup, new AppPaths(_temp.Path), identity);

    private async Task<PreflightReport> RunAsync(Core.Platform.IHostIdentity? identity = null)
        => await Create(identity).RunAsync(_server, cancellationToken: TestContext.Current.CancellationToken);

    private static PreflightCheck Single(PreflightReport report, string kind)
        => Assert.Single(report.Checks, c => c.Kind == kind);

    [Fact]
    public async Task HappyPathIsReadyAndReportsEveryCheckThroughProgress()
    {
        var progress = new List<PreflightCheck>();
        var report = await Create().RunAsync(
            _server, new SynchronousProgress<PreflightCheck>(progress.Add), TestContext.Current.CancellationToken);

        Assert.True(report.Ready);
        Assert.Equal(report.Checks, progress);
        Assert.Equal(PreflightFindings.Connected, Single(report, PreflightCheckKinds.Connection).Finding);
        Assert.Equal("sql01", Single(report, PreflightCheckKinds.Connection).Arguments![PreflightArguments.MachineName]);
        Assert.Equal(PreflightFindings.ScopeOk, Single(report, PreflightCheckKinds.Scope).Finding);
        Assert.Equal(PreflightFindings.BackupPermissionGranted, Single(report, PreflightCheckKinds.BackupPermission).Finding);
        Assert.Equal(PreflightFindings.StagingWritable, Single(report, PreflightCheckKinds.Staging).Finding);

        var write = Single(report, PreflightCheckKinds.ServerWriteAccess);
        Assert.Equal(PreflightFindings.ServerWriteOk, write.Finding);
        Assert.Equal("model", write.Arguments![PreflightArguments.Database]);
        Assert.Empty(Directory.GetFiles(_server.StagingDirectory!));
        Assert.StartsWith(SqlServerPreflight.ProbeFilePrefix, Path.GetFileName(Assert.Single(_backup.Probes).Path), StringComparison.Ordinal);
        Assert.Equal(PreflightFindings.ServerFileReadableOk, Single(report, PreflightCheckKinds.ServerFileReadable).Finding);
    }

    [Fact]
    public async Task VersionAndEditionAreReportedAsTheirOwnCheck()
    {
        var report = await RunAsync();

        var version = Single(report, PreflightCheckKinds.Version);
        Assert.Equal(CheckStatus.Ok, version.Status);
        Assert.Equal(SqlServerPreflightFindings.VersionCompressionAvailable, version.Finding);
        Assert.False(string.IsNullOrWhiteSpace(version.Arguments![PreflightArguments.ProductName]));
        Assert.Equal(
            [PreflightCheckKinds.Connection, PreflightCheckKinds.Version],
            report.Checks.Take(2).Select(c => c.Kind));
    }

    [Fact]
    public async Task AFailedWriteMarksTheReadCheckAsNotRun()
    {
        _backup.ProbeFailure = new InvalidOperationException("The device is not ready.");

        var report = await RunAsync();

        Assert.Equal(PreflightFindings.ServerWriteFailed, Single(report, PreflightCheckKinds.ServerWriteAccess).Finding);
        var read = Single(report, PreflightCheckKinds.ServerFileReadable);
        Assert.Equal(CheckStatus.Skipped, read.Status);
        Assert.Equal(PreflightFindings.ServerFileReadSkipped, read.Finding);
    }

    [Fact]
    public async Task ConnectionFailureStopsTheRun()
    {
        _catalog.Connection = new ConnectionTestResult(false, ErrorDetail: "Login failed for user 'backup'.");

        var report = await RunAsync();

        var check = Assert.Single(report.Checks);
        Assert.Equal(PreflightFindings.ConnectionFailed, check.Finding);
        Assert.Equal("Login failed for user 'backup'.", check.Detail);
        Assert.Null(report.Environment);
        Assert.False(report.Ready);
    }

    [Fact]
    public async Task LocationIsSkippedWithoutAHostIdentity()
    {
        var withoutIdentity = await RunAsync();
        var local = await RunAsync(new FixedHostIdentity("sql01"));
        var remote = await RunAsync(new FixedHostIdentity("agent01"));

        Assert.Equal(CheckStatus.Skipped, Single(withoutIdentity, PreflightCheckKinds.ServerLocation).Status);
        Assert.Equal(PreflightFindings.ServerLocationUnknown, Single(withoutIdentity, PreflightCheckKinds.ServerLocation).Finding);
        Assert.Equal(PreflightFindings.ServerIsLocal, Single(local, PreflightCheckKinds.ServerLocation).Finding);
        Assert.Equal(PreflightFindings.ServerIsRemote, Single(remote, PreflightCheckKinds.ServerLocation).Finding);
    }

    [Fact]
    public async Task InvisibleProbeFileOnARemoteServerPointsAtTheLocalPath()
    {
        _backup.WriteProbeFile = false;

        var unknownLocation = await RunAsync();
        var remote = await RunAsync(new FixedHostIdentity("agent01"));
        _server.ServerStagingDirectory = "/var/opt/mssql/staging";
        var mapped = await RunAsync(new FixedHostIdentity("agent01"));

        Assert.Equal(PreflightFindings.ServerWriteOk, Single(unknownLocation, PreflightCheckKinds.ServerWriteAccess).Finding);
        Assert.Equal(PreflightFindings.ServerWriteFileNotVisible, Single(unknownLocation, PreflightCheckKinds.ServerFileReadable).Finding);
        Assert.Equal(PreflightFindings.ServerWriteLocalPathOnRemoteServer, Single(remote, PreflightCheckKinds.ServerWriteAccess).Finding);
        Assert.Equal(CheckStatus.Skipped, Single(remote, PreflightCheckKinds.ServerFileReadable).Status);
        Assert.Equal(PreflightFindings.ServerWriteOk, Single(mapped, PreflightCheckKinds.ServerWriteAccess).Finding);
        Assert.Equal(PreflightFindings.ServerWriteFileNotVisible, Single(mapped, PreflightCheckKinds.ServerFileReadable).Finding);
        Assert.StartsWith(
            "/var/opt/mssql/staging/" + SqlServerPreflight.ProbeFilePrefix,
            Single(mapped, PreflightCheckKinds.ServerFileReadable).Arguments![PreflightArguments.ServerPath],
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeniedDatabasesAreListed()
    {
        _catalog.Databases.Add(FakeCatalog.Online("Hr", 1024));
        _catalog.Denied.Add("Hr");

        var report = await RunAsync();

        var check = Single(report, PreflightCheckKinds.BackupPermission);
        Assert.Equal(CheckStatus.Error, check.Status);
        Assert.Equal(SqlServerPreflightFindings.BackupPermissionDenied, check.Finding);
        Assert.Equal("Hr", check.Arguments![PreflightArguments.Databases]);
        Assert.Equal("backup", check.Arguments[PreflightArguments.LoginName]);
    }

    [Fact]
    public async Task ALoginThatMayNotVerifyBackupsGetsAWarning()
    {
        _catalog.Databases.Add(FakeCatalog.Online("Hr", 1024));
        var allowed = await RunAsync();
        _catalog.Environment = _catalog.Environment with { MayVerifyBackups = false };

        var report = await RunAsync();

        Assert.Equal(SqlServerPreflightFindings.VerifyPermissionGranted, Single(allowed, SqlServerPreflightChecks.VerifyPermission).Finding);
        var check = Single(report, SqlServerPreflightChecks.VerifyPermission);
        Assert.Equal(CheckStatus.Warning, check.Status);
        Assert.Equal(SqlServerPreflightFindings.VerifyPermissionMissing, check.Finding);
        Assert.Equal("backup", check.Arguments![PreflightArguments.LoginName]);
    }

    [Fact]
    public async Task OfflineDatabasesAndEmptyScopeAreReported()
    {
        _catalog.Databases.Add(new DatabaseInfo("Old", 0, IsOnline: false, IsSystem: false, State: "OFFLINE"));
        var offline = await RunAsync();

        _server.Databases = new DatabaseSelectionOptions { Mode = DatabaseSelectionMode.ExplicitList, Include = ["Missing"] };
        var empty = await RunAsync();

        Assert.Equal(PreflightFindings.ScopeHasOfflineDatabases, Single(offline, PreflightCheckKinds.Scope).Finding);
        Assert.Equal("Old", Single(offline, PreflightCheckKinds.Scope).Arguments![PreflightArguments.Databases]);
        Assert.Equal(PreflightFindings.ScopeEmpty, Single(empty, PreflightCheckKinds.Scope).Finding);
        Assert.Equal(PreflightFindings.BackupPermissionSkippedNoOnlineDatabases, Single(empty, PreflightCheckKinds.BackupPermission).Finding);
    }

    [Fact]
    public async Task UnwritableStagingSkipsTheSqlServerProbe()
    {
        var blocker = Path.Combine(_temp.Path, "file");
        await File.WriteAllTextAsync(blocker, "x", TestContext.Current.CancellationToken);
        _server.StagingDirectory = Path.Combine(blocker, "staging");

        var report = await RunAsync();

        Assert.Equal(PreflightFindings.StagingNotWritable, Single(report, PreflightCheckKinds.Staging).Finding);
        Assert.Equal(PreflightFindings.ServerWriteSkippedStagingNotWritable, Single(report, PreflightCheckKinds.ServerWriteAccess).Finding);
        Assert.Empty(_backup.Probes);
    }

    [Fact]
    public async Task CompressionWarningOnEditionsWithoutCompression()
    {
        _catalog.Environment = _catalog.Environment with { Edition = "Express Edition (64-bit)", EngineEdition = 4 };

        var report = await RunAsync();

        Assert.Equal(SqlServerPreflightFindings.CompressionUnsupported, Single(report, SqlServerPreflightChecks.Compression).Finding);
        Assert.True(report.Ready);
    }

    [Fact]
    public async Task ScheduleOverlapIsAWarningWhenRunThroughCore()
    {
        _options.Servers.Add(new ServerProfile { Id = "hr", Name = "HR" });
        _options.Servers.Add(new ServerProfile { Id = "crm", Jobs = [Laganor.Core.Jobs.BackupJob.ImplicitFull("0 0 5 * * ?")] });
        var engine = new SqlServerEngine(
            _catalog,
            _backup,
            Create(),
            new SqlServerProvisioner(new SqlConnectionFactory(), NullLogger<SqlServerProvisioner>.Instance),
            new SqlServerChain(new SqlConnectionFactory(), NullLogger<SqlServerChain>.Instance),
            new SqlServerRestore(new SqlConnectionFactory(), NullLogger<SqlServerRestore>.Instance));
        var preflight = new ServerPreflight(new StaticOptionsMonitor<LaganorOptions>(_options), new DatabaseEngineRegistry([engine]));

        var engineOnly = await RunAsync();
        var report = await preflight.RunAsync(_server, cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(engineOnly.Checks, c => c.Kind == PreflightCheckKinds.Schedule);
        Assert.Equal(engineOnly.Checks.Count + 1, report.Checks.Count);
        var check = Single(report, PreflightCheckKinds.Schedule);
        Assert.Equal(PreflightFindings.ScheduleOverlapsOtherServers, check.Finding);
        Assert.Equal("HR", check.Arguments![PreflightArguments.Servers]);
    }

    [Theory]
    [InlineData(750, CheckStatus.Ok, PreflightFindings.DiskSpaceOk)]
    [InlineData(749, CheckStatus.Error, PreflightFindings.DiskSpaceInsufficient)]
    public void DiskSpaceIsEnoughForTheLargestBackupBecauseEachIsDeletedOnceUploaded(long free, CheckStatus status, string finding)
    {
        var (actualStatus, actualFinding, required) = SqlServerPreflight.EstimateDiskSpace(free, [400, 1000], nativeCompression: false, laganorCompression: false, concurrentBackups: 1);

        Assert.Equal(status, actualStatus);
        Assert.Equal(finding, actualFinding);
        Assert.Equal(750, required);
    }

    [Fact]
    public void TheEstimateGrowsWithTheBackupsStagedAtOnceNotWithRetention()
    {
        var (_, _, required) = SqlServerPreflight.EstimateDiskSpace(long.MaxValue, [1000, 1000, 1000], nativeCompression: true, laganorCompression: false, concurrentBackups: 2);

        Assert.Equal(300 * 2, required);
    }

    [Theory]
    [InlineData(true, false, 300)]
    [InlineData(false, true, 750 + 300)]
    [InlineData(false, false, 750)]
    public void ABackupLaganorCompressesNeedsRoomForBothCopiesWhileItIsCompressed(bool native, bool laganor, long staged)
        => Assert.Equal(staged, SqlServerPreflight.StagedBytes(1000, native, laganor));

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
