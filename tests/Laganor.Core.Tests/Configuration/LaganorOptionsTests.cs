using Laganor.Core.Configuration;
using Xunit;

namespace Laganor.Core.Tests.Configuration;

public sealed class LaganorOptionsTests
{
    private readonly AppPaths _paths = new(Path.Combine("data", "laganor"));

    [Fact]
    public void DefaultsAreNeutral()
    {
        var options = new LaganorOptions();

        Assert.Equal("Laganor", LaganorOptions.SectionName);
        Assert.Equal("UTC", options.Schedule.TimeZone);
        Assert.Equal("0 0 3 * * ?", options.Schedule.Cron);
        Assert.Null(options.Backup.StagingDirectory);
        Assert.Empty(options.Servers);
    }

    [Fact]
    public void StagingForPrefersServerDirectoryThenRootThenDataDirectory()
    {
        var options = new LaganorOptions();
        var server = new ServerProfile { Id = "erp" };

        Assert.Equal(Path.Combine(_paths.StagingDirectory, "erp"), options.StagingFor(server, _paths));

        options.Backup.StagingDirectory = "root";
        Assert.Equal(Path.Combine("root", "erp"), options.StagingFor(server, _paths));

        server.StagingDirectory = "own";
        Assert.Equal("own", options.StagingFor(server, _paths));
    }

    [Fact]
    public void JobsForFallsBackToAnImplicitFullJobOnTheDefaultSchedule()
    {
        var options = new LaganorOptions();
        var server = new ServerProfile { Id = "erp" };

        var implicitJob = Assert.Single(options.JobsFor(server));
        Assert.Equal(Laganor.Core.Jobs.ScheduleRepeat.Cron, implicitJob.Schedule.Repeat);
        Assert.Equal(options.Schedule.Cron, implicitJob.Schedule.Cron);
        Assert.Equal(Laganor.Core.Engines.BackupKind.Full, implicitJob.Kind);

        server.Jobs.Add(Laganor.Core.Jobs.BackupJob.ImplicitFull("0 30 1 * * ?"));
        Assert.Equal("0 30 1 * * ?", Assert.Single(options.JobsFor(server)).Schedule.Cron);
    }

    [Fact]
    public void FindServerMatchesIdBeforeName()
    {
        var options = new LaganorOptions();
        var byName = new ServerProfile { Id = "other", Name = "erp" };
        var byId = new ServerProfile { Id = "erp", Name = "Main" };
        options.Servers.AddRange([byName, byId]);

        Assert.Same(byId, options.FindServer("ERP"));
        Assert.Same(byId, options.FindServer("main"));
        Assert.Null(options.FindServer("missing"));
    }
}
