using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.History;
using Laganor.Persistence.History;
using Laganor.Persistence.Settings;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class RunHistoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheCoreRunHistoryIsTheDatabaseOne()
    {
        await using var database = await TestDatabase.CreateAsync();

        Assert.IsType<DatabaseRunHistory>(database.Provider.GetRequiredService<IRunHistory>());
        Assert.Same(database.Provider.GetRequiredService<IRunHistory>(), database.History);
    }

    [Fact]
    public async Task AReportRoundTripsAsRowsNotAsABlob()
    {
        await using var database = await TestDatabase.CreateAsync();
        var started = new DateTimeOffset(2026, 11, 30, 2, 0, 0, 123, TimeSpan.Zero);
        var report = Samples.Run("erp", started, RunTrigger.Manual, Samples.Success("Sales"), Samples.Failure("Stock")) with
        {
            FailureDetail = "detail",
        };

        var id = await database.History.AppendEntryAsync(report, Ct);
        var entry = (await database.History.GetAsync(id, Ct))!;

        Assert.Equal(RunOutcome.CompletedWithErrors, entry.Outcome);
        Assert.Equal(report.StartedUtc, entry.Report.StartedUtc);
        Assert.Equal(report.FinishedUtc, entry.Report.FinishedUtc);
        Assert.Equal(report.ServerId, entry.Report.ServerId);
        Assert.Equal(report.ServerName, entry.Report.ServerName);
        Assert.Equal(report.EngineId, entry.Report.EngineId);
        Assert.Equal(report.Trigger, entry.Report.Trigger);
        Assert.Equal(report.FailureDetail, entry.Report.FailureDetail);
        Assert.Equal(report.Results, entry.Report.Results);
        Assert.Equal(2, database.Scalar($"SELECT COUNT(*) FROM backup_run_databases WHERE run_id = {id}"));
        Assert.Equal(1, database.Scalar($"SELECT COUNT(*) FROM backup_runs WHERE id = {id} AND outcome = 'completed-with-errors' AND trigger = 'manual' AND succeeded_count = 1 AND failed_count = 1"));
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM backup_run_databases WHERE status = 'failed' AND failed_phase = 'uploading'"));
    }

    [Theory]
    [InlineData(false, null, 1, 0, RunOutcome.Succeeded)]
    [InlineData(false, null, 1, 1, RunOutcome.CompletedWithErrors)]
    [InlineData(false, null, 0, 2, RunOutcome.Failed)]
    [InlineData(false, BackupRunFailure.ConnectionFailed, 0, 0, RunOutcome.Failed)]
    [InlineData(true, null, 1, 0, RunOutcome.Cancelled)]
    [InlineData(false, null, 0, 0, RunOutcome.Succeeded)]
    public void OutcomesAreDerivedFromTheReport(bool cancelled, BackupRunFailure? failure, int succeeded, int failed, RunOutcome expected)
    {
        var results = Enumerable.Range(0, succeeded).Select(i => Samples.Success($"ok{i}"))
            .Concat(Enumerable.Range(0, failed).Select(i => Samples.Failure($"bad{i}")))
            .ToList();
        var report = new BackupRunReport(TestDatabase.Start, results) { Cancelled = cancelled, Failure = failure };

        Assert.Equal(expected, DatabaseRunHistory.OutcomeOf(report));
    }

    [Fact]
    public async Task QueriesFilterByServerTimeRangeOutcomeAndTrigger()
    {
        await using var database = await TestDatabase.CreateAsync();
        var day = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        await database.History.AppendAsync(Samples.Run("erp", day.AddHours(1)), Ct);
        await database.History.AppendAsync(Samples.Run("erp", day.AddHours(25), RunTrigger.Manual), Ct);
        await database.History.AppendAsync(Samples.Run("erp", day.AddHours(49), RunTrigger.Scheduled, Samples.Failure("Sales")), Ct);
        await database.History.AppendAsync(Samples.Run("shop", day.AddHours(26)), Ct);
        await database.History.AppendAsync(Samples.Run("shop", day.AddHours(27)) with { Cancelled = true }, Ct);

        var erp = await database.History.QueryAsync(new RunHistoryQuery { ServerId = "erp" }, Ct);
        var secondDay = await database.History.QueryAsync(new RunHistoryQuery { FromUtc = day.AddDays(1), ToUtc = day.AddDays(2) }, Ct);
        var failedOrCancelled = await database.History.QueryAsync(
            new RunHistoryQuery { Outcomes = [RunOutcome.Failed, RunOutcome.Cancelled] }, Ct);
        var manual = await database.History.QueryAsync(new RunHistoryQuery { Trigger = RunTrigger.Manual }, Ct);
        var combined = await database.History.QueryAsync(
            new RunHistoryQuery { ServerId = "shop", Outcomes = [RunOutcome.Succeeded], FromUtc = day }, Ct);

        Assert.Equal([day.AddHours(49), day.AddHours(25), day.AddHours(1)], erp.Items.Select(e => e.Report.StartedUtc));
        Assert.Equal([day.AddHours(27), day.AddHours(26), day.AddHours(25)], secondDay.Items.Select(e => e.Report.StartedUtc));
        Assert.Equal([RunOutcome.Failed, RunOutcome.Cancelled], failedOrCancelled.Items.Select(e => e.Outcome));
        Assert.Equal("erp", Assert.Single(manual.Items).Report.ServerId);
        Assert.Equal(day.AddHours(26), Assert.Single(combined.Items).Report.StartedUtc);
    }

    [Fact]
    public async Task PagesAreStableAndCountTheWholeResult()
    {
        await using var database = await TestDatabase.CreateAsync();
        for (var i = 0; i < 7; i++)
        {
            await database.History.AppendAsync(Samples.Run("erp", TestDatabase.Start.AddMinutes(i)), Ct);
        }

        await database.History.AppendAsync(Samples.Run("erp", TestDatabase.Start.AddMinutes(3)), Ct);

        var pages = new List<Page<RunHistoryEntry>>();
        for (var offset = 0; offset < 8; offset += 3)
        {
            pages.Add(await database.History.QueryAsync(new RunHistoryQuery { Offset = offset, Limit = 3 }, Ct));
        }

        Assert.All(pages, p => Assert.Equal(8, p.TotalCount));
        Assert.Equal([3, 3, 2], pages.Select(p => p.Items.Count));
        Assert.Equal([true, true, false], pages.Select(p => p.HasMore));
        var all = pages.SelectMany(p => p.Items).ToList();
        Assert.Equal(8, all.Select(e => e.Id).Distinct().Count());
        Assert.Equal(all.OrderByDescending(e => e.Report.StartedUtc).ThenByDescending(e => e.Id).Select(e => e.Id), all.Select(e => e.Id));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => database.History.QueryAsync(new RunHistoryQuery { Limit = 501 }, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => database.History.QueryAsync(new RunHistoryQuery { Offset = -1 }, Ct));
    }

    [Fact]
    public async Task GetRecentReturnsTheNewestReportsFirst()
    {
        await using var database = await TestDatabase.CreateAsync();
        await database.History.AppendAsync(Samples.Run("erp", TestDatabase.Start.AddHours(-2)), Ct);
        await database.History.AppendAsync(Samples.Run("erp", TestDatabase.Start), Ct);
        await database.History.AppendAsync(Samples.Run("erp", TestDatabase.Start.AddHours(-1)), Ct);

        var recent = await database.History.GetRecentAsync(2, Ct);

        Assert.Equal([TestDatabase.Start, TestDatabase.Start.AddHours(-1)], recent.Select(r => r.StartedUtc));
    }

    [Fact]
    public async Task PruningUsesTheHistoryRetentionSettingAndRemovesDatabaseRows()
    {
        await using var database = await TestDatabase.CreateAsync();
        var now = TestDatabase.Start;
        await database.History.AppendAsync(Samples.Run("erp", now.AddDays(-401), RunTrigger.Scheduled, Samples.Success("a"), Samples.Success("b")), Ct);
        await database.History.AppendAsync(Samples.Run("erp", now.AddDays(-399)), Ct);
        await database.History.AppendAsync(Samples.Run("erp", now.AddDays(-31)), Ct);
        await database.History.AppendAsync(Samples.Run("erp", now.AddDays(-1)), Ct);

        var byDefault = await database.History.PruneAsync(Ct);
        Assert.Equal(1, byDefault);
        Assert.Equal(3, database.Scalar("SELECT COUNT(*) FROM backup_run_databases"));

        await database.Settings.UpdateAsync(SettingsSections.History, new HistoryOptions { RetentionDays = 30 }, 0, Ct);
        var shortened = await database.History.PruneAsync(Ct);

        Assert.Equal(2, shortened);
        Assert.Equal(now.AddDays(-1), Assert.Single((await database.History.QueryAsync(new RunHistoryQuery(), Ct)).Items).Report.StartedUtc);
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM backup_run_databases"));
    }
}
