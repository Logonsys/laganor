using Laganor.Core.Backup;
using Laganor.Server.Operations;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class BackupProgressTrackerTests
{
    private static BackupProgress Upload(string target, int percent)
        => new(BackupPhase.Uploading, "erp", 1, 1, 1000) { TargetId = target, Percent = percent, TransferredBytes = percent * 10 };

    [Fact]
    public void TheFirstEventOfEveryTargetIsReportedEvenWhenTheyArriveTogether()
    {
        var tracker = new BackupProgressTracker(TimeProvider.System);
        tracker.Next(new BackupProgress(BackupPhase.Encrypting, "erp", 1, 1, 1000));

        var first = tracker.Next(Upload("offsite", 0));
        var second = tracker.Next(Upload("vault", 0));

        Assert.Equal("offsite", first?.TargetId);
        Assert.Equal("vault", second?.TargetId);
    }

    [Fact]
    public void RepeatedEventsOfOneTargetWithoutVisibleChangeAreHeldBack()
    {
        var tracker = new BackupProgressTracker(TimeProvider.System);
        tracker.Next(new BackupProgress(BackupPhase.Encrypting, "erp", 1, 1, 1000));
        Assert.NotNull(tracker.Next(Upload("offsite", 0)));

        Assert.Null(tracker.Next(Upload("offsite", 0)));
    }
}
