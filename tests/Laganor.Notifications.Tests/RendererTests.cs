using System.Globalization;
using Laganor.Core.Notifications;
using Xunit;

namespace Laganor.Notifications.Tests;

public sealed class RendererTests
{
    private static readonly CultureInfo _english = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo _turkish = CultureInfo.GetCultureInfo("tr");

    [Fact]
    public void ARunWithAFailedBackupNamesTheSourceTheCountAndTheReasonWithFailuresFirst()
    {
        var message = Samples.Message();

        Assert.Equal("Backup completed with errors: ERP production", message.Subject);
        Assert.Equal("1 of 2 backups failed or were stored only in part.", message.Summary);
        Assert.Equal(
            ["Laganor server: backup-01", "Source: ERP production", "Job: Nightly full", "Started: 2026-12-04 02:03:30Z", "Duration: 00:12:04", "Started by: the schedule", "Backup size: 5.00\u00a0GiB"],
            message.Lines.Select(l => l.Label + ": " + l.Value));
        Assert.Equal(["Sales <archive>", "Billing"], message.Units.Select(u => u.Name));
        Assert.Equal("full, failed: Access was denied. (storage.access-denied)", message.Units[0].Text);
        Assert.Equal("full, stored, 5.00\u00a0GiB", message.Units[1].Text);
        Assert.Equal("Backups", message.UnitsHeading);
        Assert.Contains("backup-01", message.Footer, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSameEventReadsInTurkishWithTurkishNumberFormat()
    {
        var message = Samples.Message(language: "tr");

        Assert.Equal("Yedekleme hatalarla tamamland\u0131: ERP production", message.Subject);
        Assert.Equal("2 yedekten 1 tanesi ba\u015far\u0131s\u0131z oldu ya da yaln\u0131zca k\u0131smen depoland\u0131.", message.Summary);
        Assert.Contains(message.Lines, l => l is { Label: "Ba\u015flatan", Value: "zamanlama" });
        Assert.Contains(message.Lines, l => l is { Label: "Yedek boyutu", Value: "5,00\u00a0GiB" });
        Assert.Equal("tam, ba\u015far\u0131s\u0131z: Eri\u015fim reddedildi. (storage.access-denied)", message.Units[0].Text);
    }

    [Theory]
    [InlineData(NotificationEventKinds.BackupSucceeded, 1, "Backup succeeded: ERP", "The backup was taken and stored.")]
    [InlineData(NotificationEventKinds.BackupSucceeded, 3, "Backup succeeded: ERP", "All 3 backups were taken and stored.")]
    [InlineData(NotificationEventKinds.BackupFailed, 2, "Backup failed: ERP", "No backup was stored.")]
    [InlineData(NotificationEventKinds.BackupFailed, 0, "Backup failed: ERP", "The run stopped before any backup was taken.")]
    [InlineData(NotificationEventKinds.BackupPartial, 2, "Backup completed with errors: ERP", "Every backup was stored, but applying the retention rules failed.")]
    public void TheSummaryFollowsTheKindAndTheNumberOfBackups(string kind, int units, string subject, string summary)
    {
        var outcome = kind == NotificationEventKinds.BackupFailed ? NotificationOutcomes.Failed : NotificationOutcomes.Succeeded;
        var notification = new NotificationEvent(kind, NotificationSeverity.Information, Samples.Now)
        {
            SourceName = "ERP",
            Units = [.. Enumerable.Range(1, units).Select(i => new NotificationUnit("db" + i.ToString(CultureInfo.InvariantCulture), outcome))],
        };

        var message = new NotificationRenderer(null, "host").Render(notification, _english);

        Assert.Equal(subject, message.Subject);
        Assert.Equal(summary, message.Summary);
    }

    [Fact]
    public void SkippedDatabasesAreNotCountedAsStoredAndAnAllSkippedRunSaysSo()
    {
        NotificationEvent Event(params string[] outcomes) => new(NotificationEventKinds.BackupSucceeded, NotificationSeverity.Information, Samples.Now)
        {
            SourceName = "ERP",
            Units = [.. outcomes.Select((o, i) => new NotificationUnit("db" + i.ToString(CultureInfo.InvariantCulture), o))],
        };
        var renderer = new NotificationRenderer(null, "host");

        var some = renderer.Render(Event(NotificationOutcomes.Succeeded, NotificationOutcomes.Skipped, NotificationOutcomes.Skipped), _english);
        var all = renderer.Render(Event(NotificationOutcomes.Skipped, NotificationOutcomes.Skipped), _english);

        Assert.Equal("1 backups were taken and stored; 2 databases are backed up on another server.", some.Summary);
        Assert.StartsWith("Nothing was backed up here", all.Summary, StringComparison.Ordinal);
        Assert.Equal("skipped", all.Units[0].Text);
    }

    [Fact]
    public void ARestoreNamesTheDatabaseWhereItWentAndTheReasonCodeWhenNoTextIsKnown()
    {
        var notification = new NotificationEvent(NotificationEventKinds.RestoreFailed, NotificationSeverity.Critical, Samples.Now)
        {
            SourceName = "ERP production",
            Database = "Billing",
            DestinationDatabase = "Billing_check",
            DestinationSource = "drill-01",
            StartedBy = "emre",
            FailureCode = "core.hash-mismatch",
        };

        var message = new NotificationRenderer(null, "host").Render(notification, _english);

        Assert.Equal("Restore failed: Billing, ERP production", message.Subject);
        Assert.Equal("The restore failed.", message.Summary);
        Assert.Contains(message.Lines, l => l is { Label: "Restored to", Value: "Billing_check (drill-01)" });
        Assert.Contains(message.Lines, l => l is { Label: "Started by", Value: "emre" });
        Assert.Contains(message.Lines, l => l is { Label: "Reason", Value: "core.hash-mismatch" });
        Assert.Null(message.UnitsHeading);
    }

    [Fact]
    public void AMissedStartAndAnOverdueJobNameTheJobTheTimesAndTheThreshold()
    {
        var missed = Samples.Message(new NotificationEvent(NotificationEventKinds.BackupMissed, NotificationSeverity.Warning, Samples.Now)
        {
            SourceId = "erp",
            SourceName = "ERP production",
            JobName = "Nightly full",
            ScheduledUtc = Samples.Now.AddHours(-3),
            FailureCode = "job.start-too-late",
        });
        var overdue = Samples.Message(
            new NotificationEvent(NotificationEventKinds.BackupOverdue, NotificationSeverity.Critical, Samples.Now)
            {
                SourceId = "erp",
                SourceName = "ERP production",
                JobName = "Nightly full",
                Threshold = TimeSpan.FromHours(26),
                FailureCode = "job.no-recent-success",
            },
            "tr");

        Assert.Equal("Backup start missed: Nightly full, ERP production", missed.Subject);
        Assert.Equal("A scheduled backup did not start. The job waits for its next start.", missed.Summary);
        Assert.Contains(missed.Lines, l => l is { Label: "Scheduled start", Value: "2026-12-03 23:15:30Z" });
        Assert.Contains(missed.Lines, l => l.Label == "Reason" && l.Value.Contains("job.start-too-late", StringComparison.Ordinal));
        Assert.DoesNotContain(missed.Lines, l => l.Label == "Last successful backup");
        Assert.Equal("Yak\u0131n zamanda yedek yok: Nightly full, ERP production", overdue.Subject);
        Assert.Contains(overdue.Lines, l => l is { Label: "Son ba\u015far\u0131l\u0131 yedek", Value: "hi\u00e7" });
        Assert.Contains(overdue.Lines, l => l is { Label: "Alarm e\u015fi\u011fi", Value: "26:00:00" });
    }

    [Fact]
    public void ALongRunListsTheFirstFortyBackupsAndCountsTheRest()
    {
        var notification = new NotificationEvent(NotificationEventKinds.BackupSucceeded, NotificationSeverity.Information, Samples.Now)
        {
            SourceName = "ERP",
            Units = [.. Enumerable.Range(1, 45).Select(i => new NotificationUnit("db" + i.ToString(CultureInfo.InvariantCulture), NotificationOutcomes.Succeeded))],
        };

        var message = new NotificationRenderer(null, "host").Render(notification, _turkish);

        Assert.Equal(NotificationRenderer.MaxUnitLines + 1, message.Units.Count);
        Assert.Equal("ve 5 tane daha", message.Units[^1].Name);
    }

    [Fact]
    public void EveryTextExistsInBothLanguages()
    {
        foreach (var kind in NotificationEventKinds.Subscribable.Append(NotificationEventKinds.Test))
        {
            foreach (var culture in new[] { _english, _turkish })
            {
                Assert.NotNull(NotificationText.Find("subject." + kind, culture));
            }

            Assert.NotEqual(NotificationText.Find("subject." + kind, _english), NotificationText.Find("subject." + kind, _turkish));
        }
    }
}
