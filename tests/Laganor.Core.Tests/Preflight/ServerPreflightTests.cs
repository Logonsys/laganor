using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Preflight;

public sealed class ServerPreflightTests
{
    private readonly LaganorOptions _options = new();
    private readonly FakeEngine _engine = FakeEngine.LogicalDump();
    private readonly ServerProfile _server = new() { Id = "shop", Name = "Shop", Engine = FakeEngine.LogicalDumpId };

    public ServerPreflightTests() => _options.Servers.Add(_server);

    private ServerPreflight Create()
        => new(new StaticOptionsMonitor<LaganorOptions>(_options), new DatabaseEngineRegistry([_engine]));

    [Fact]
    public async Task EngineChecksAreReportedThroughProgressAndTheReport()
    {
        var progress = new RecordingProgress<PreflightCheck>();

        var report = await Create().RunAsync(_server, progress, TestContext.Current.CancellationToken);

        Assert.True(report.Ready);
        Assert.Equal(2, report.Checks.Count);
        var check = report.Checks[0];
        Assert.Equal(PreflightCheckKinds.Connection, check.Kind);
        Assert.Equal(PreflightFindings.Connected, check.Finding);
        Assert.Equal(PreflightFindings.ScheduleNoOverlap, report.Checks[1].Finding);
        Assert.Equal(CheckStatus.Ok, report.Checks[1].Status);
        Assert.Equal(report.Checks, progress.Items);
    }

    [Fact]
    public async Task UnknownEngineIsAnErrorCheck()
    {
        _server.Engine = "nope";
        var progress = new RecordingProgress<PreflightCheck>();

        var report = await Create().RunAsync(_server, progress, TestContext.Current.CancellationToken);

        var check = Assert.Single(report.Checks);
        Assert.Equal(PreflightCheckKinds.Engine, check.Kind);
        Assert.Equal(CheckStatus.Error, check.Status);
        Assert.Equal(PreflightFindings.UnknownEngine, check.Finding);
        Assert.Equal("nope", check.Arguments![PreflightArguments.Engine]);
        Assert.Contains(FakeEngine.LogicalDumpId, check.Detail, StringComparison.Ordinal);
        Assert.False(report.Ready);
        Assert.Null(report.Environment);
        Assert.Equal(report.Checks, progress.Items);
    }

    [Fact]
    public async Task ScheduleOverlapIsAWarningAddedAfterTheEngineChecks()
    {
        _options.Servers.Add(new ServerProfile { Id = "hr", Name = "HR", Engine = "anything" });
        _options.Servers.Add(new ServerProfile { Id = "crm", Jobs = [Laganor.Core.Jobs.BackupJob.ImplicitFull("0 0 5 * * ?")] });
        _options.Servers.Add(new ServerProfile { Id = "off", Enabled = false });
        var progress = new RecordingProgress<PreflightCheck>();

        var report = await Create().RunAsync(_server, progress, TestContext.Current.CancellationToken);

        var check = report.Checks[^1];
        Assert.Equal(PreflightCheckKinds.Schedule, check.Kind);
        Assert.Equal(CheckStatus.Warning, check.Status);
        Assert.Equal(PreflightFindings.ScheduleOverlapsOtherServers, check.Finding);
        Assert.Equal("HR", check.Arguments![PreflightArguments.Servers]);
        Assert.True(report.Ready);
        Assert.Equal(report.Checks, progress.Items);
    }

    [Fact]
    public async Task DisabledScheduleSkipsTheOverlapCheck()
    {
        _options.Servers.Add(new ServerProfile { Id = "hr" });
        _options.Schedule.Enabled = false;

        var report = await Create().RunAsync(_server, cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(report.Checks, c => c.Kind == PreflightCheckKinds.Schedule);
    }
}
