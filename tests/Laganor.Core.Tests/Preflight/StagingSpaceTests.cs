using Laganor.Core.Configuration;
using Laganor.Core.Jobs;
using Laganor.Core.Preflight;
using Xunit;

namespace Laganor.Core.Tests.Preflight;

public sealed class StagingSpaceTests
{
    [Fact]
    public void ASourceWithoutJobsStagesOneBackupAtATime()
        => Assert.Equal(1, StagingSpace.ConcurrentBackups(new ServerProfile()));

    [Fact]
    public void TheMostParallelEnabledJobSetsHowManyBackupsAreStagedAtOnce()
    {
        var server = new ServerProfile
        {
            Jobs =
            [
                new BackupJob { Id = "nightly", Parallelism = 2 },
                new BackupJob { Id = "weekly", Parallelism = 4 },
                new BackupJob { Id = "paused", Parallelism = 8, Enabled = false },
                new BackupJob { Id = "broken", Parallelism = 0 },
            ],
        };

        Assert.Equal(4, StagingSpace.ConcurrentBackups(server));
    }

    [Fact]
    public void TheNeedIsTheLargestBackupsStagedAtOnceNotEveryBackupOfARun()
    {
        long[] backups = [100, 700, 300, 500];

        Assert.Equal(700, StagingSpace.Required(backups, 1));
        Assert.Equal(1200, StagingSpace.Required(backups, 2));
        Assert.Equal(1600, StagingSpace.Required(backups, 16));
        Assert.Equal(700, StagingSpace.Required(backups, 0));
    }

    [Theory]
    [InlineData(700, CheckStatus.Ok, PreflightFindings.DiskSpaceOk)]
    [InlineData(699, CheckStatus.Error, PreflightFindings.DiskSpaceInsufficient)]
    public void TooLittleSpaceForTheStagedBackupsIsAnError(long free, CheckStatus status, string finding)
        => Assert.Equal((status, finding), StagingSpace.Verdict(free, 700));
}
