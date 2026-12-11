using Laganor.Core.Backup;
using Laganor.Core.Notifications;
using Xunit;

namespace Laganor.Core.Tests.Notifications;

public sealed class BackupRunEventsTests
{
    private static readonly DateTimeOffset _start = new(2026, 12, 4, 1, 0, 0, TimeSpan.Zero);

    private static BackupResult Result(string database, BackupStatus status, long size = 100, string? code = null, params BackupCopyResult[] copies) => new()
    {
        Database = database,
        Status = status,
        SizeBytes = size,
        ErrorCode = code,
        Copies = copies,
    };

    private static BackupRunReport Report(params BackupResult[] results) => new(_start, results)
    {
        ServerId = "erp",
        ServerName = "ERP production",
        EngineId = "sqlserver",
        FinishedUtc = _start.AddMinutes(5),
        Trigger = RunTrigger.Scheduled,
        JobName = "Nightly",
    };

    [Fact]
    public void ARunWhereEverythingWasStoredIsASuccessWithTheTotalSize()
    {
        var notification = BackupRunEvents.From(Report(Result("a", BackupStatus.Success, 100), Result("b", BackupStatus.Success, 250)))!;

        Assert.Equal((NotificationEventKinds.BackupSucceeded, NotificationSeverity.Information), (notification.Kind, notification.Severity));
        Assert.Equal(("erp", "ERP production", "sqlserver", "Nightly", "scheduled"), (notification.SourceId, notification.SourceName, notification.EngineId, notification.JobName, notification.Trigger));
        Assert.Equal((350L, TimeSpan.FromMinutes(5), _start.AddMinutes(5)), (notification.SizeBytes, notification.Duration, notification.OccurredUtc));
        Assert.Null(notification.FailureCode);
        Assert.All(notification.Units, u => Assert.Equal((NotificationOutcomes.Succeeded, (string?)null), (u.Outcome, u.FailureCode)));
    }

    [Fact]
    public void ARunWithSomeFailuresCompletedWithErrorsAndNamesTheReasonOfEach()
    {
        var notification = BackupRunEvents.From(Report(
            Result("a", BackupStatus.Success, 100),
            Result("b", BackupStatus.Failed, 70, "engine.backup-failed"),
            Result("c", BackupStatus.Partial, 30, null, new BackupCopyResult("vault", BackupCopyStatus.Failed) { ErrorCode = "storage.access-denied" })))!;

        Assert.Equal((NotificationEventKinds.BackupPartial, NotificationSeverity.Warning), (notification.Kind, notification.Severity));
        Assert.Equal(130, notification.SizeBytes);
        Assert.Equal(
            [("a", NotificationOutcomes.Succeeded, null, 100L), ("b", NotificationOutcomes.Failed, "engine.backup-failed", null), ("c", NotificationOutcomes.Partial, "storage.access-denied", 30L)],
            notification.Units.Select(u => (u.Name, u.Outcome, u.FailureCode, u.SizeBytes)));
    }

    [Fact]
    public void ARunThatStoredNothingOrNeverStartedFailed()
    {
        var nothingStored = BackupRunEvents.From(Report(Result("a", BackupStatus.Failed), Result("b", BackupStatus.Failed)))!;
        var noConnection = BackupRunEvents.From(Report() with { Failure = BackupRunFailure.ConnectionFailed })!;

        Assert.Equal((NotificationEventKinds.BackupFailed, NotificationSeverity.Critical), (nothingStored.Kind, nothingStored.Severity));
        Assert.Equal(NotificationEventKinds.BackupFailed, noConnection.Kind);
        Assert.Equal(Laganor.Core.Preflight.PreflightFindings.ConnectionFailed, noConnection.FailureCode);
        Assert.Empty(noConnection.Units);
    }

    [Fact]
    public void ARetentionFailureAfterACompleteRunIsReportedAsCompletedWithErrors()
    {
        var notification = BackupRunEvents.From(Report(Result("a", BackupStatus.Success)) with { RetentionErrorCode = "storage.unreachable" })!;

        Assert.Equal(NotificationEventKinds.BackupPartial, notification.Kind);
        Assert.Equal("storage.unreachable", notification.FailureCode);
    }

    [Fact]
    public void ACancelledRunAndARunRefusedBecauseAnotherIsRunningSendNothing()
    {
        Assert.Null(BackupRunEvents.From(Report(Result("a", BackupStatus.Success)) with { Cancelled = true }));
        Assert.Null(BackupRunEvents.From(Report() with { Failure = BackupRunFailure.RunAlreadyInProgress }));
    }

    [Fact]
    public void AChannelCarriesAnEventOnlyWhenItIsOnSubscribedAndInScope()
    {
        var channel = new NotificationChannel { Id = "ops", Name = "Ops", Kind = "webhook", Events = [NotificationEventKinds.BackupFailed], SourceIds = ["erp"] };
        var failed = new NotificationEvent(NotificationEventKinds.BackupFailed, NotificationSeverity.Critical, _start) { SourceId = "erp" };

        Assert.True(channel.Carries(failed));
        Assert.False(channel.Carries(failed with { SourceId = "crm" }));
        Assert.False(channel.Carries(failed with { SourceId = null }));
        Assert.False(channel.Carries(new NotificationEvent(NotificationEventKinds.BackupSucceeded, NotificationSeverity.Information, _start) { SourceId = "erp" }));
        channel.Enabled = false;
        Assert.False(channel.Carries(failed));
        channel.Enabled = true;
        channel.SourceIds = null;
        Assert.True(channel.Carries(failed with { SourceId = "crm" }));
    }
}
