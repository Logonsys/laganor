using Laganor.Core.Backup;
using Laganor.Persistence.Audit;
using Laganor.Persistence.History;
using Laganor.Persistence.Storage;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class TimeRepresentationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Istanbul = TimeSpan.FromHours(3);
    private static readonly TimeSpan NewYorkSummer = TimeSpan.FromHours(-4);
    private static readonly TimeSpan NewYorkWinter = TimeSpan.FromHours(-5);
    private static readonly TimeSpan BerlinWinter = TimeSpan.FromHours(1);
    private static readonly TimeSpan BerlinSummer = TimeSpan.FromHours(2);

    [Fact]
    public void TimestampsAreStoredAsUnixMillisecondsInUtc()
    {
        var local = new DateTimeOffset(2026, 3, 29, 3, 30, 0, 250, BerlinSummer);

        var stored = UtcMillisecondsConverter.ToStored(local);
        var back = UtcMillisecondsConverter.FromStored(stored);

        Assert.Equal(local.ToUnixTimeMilliseconds(), stored);
        Assert.Equal(local, back);
        Assert.Equal(TimeSpan.Zero, back.Offset);
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 30, 0, 250, TimeSpan.Zero), back);
    }

    [Fact]
    public void PrecisionIsOneMillisecond()
    {
        var precise = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero).AddTicks(12_345);

        Assert.Equal(precise.AddTicks(-2_345), UtcMillisecondsConverter.Truncate(precise));
    }

    [Fact]
    public async Task TheColumnHoldsAnIntegerThatSqliteCanReadAsATime()
    {
        await using var database = await TestDatabase.CreateAsync();
        var started = new DateTimeOffset(2026, 11, 1, 1, 30, 0, NewYorkSummer);

        var id = await database.History.AppendEntryAsync(Samples.Run("erp", started), Ct);

        Assert.Equal(started.ToUnixTimeMilliseconds(), database.Scalar($"SELECT started_utc FROM backup_runs WHERE id = {id}"));
        Assert.Equal(1, database.Scalar($"SELECT typeof(started_utc) = 'integer' FROM backup_runs WHERE id = {id}"));
        Assert.Equal(1, database.Scalar($"SELECT datetime(started_utc / 1000, 'unixepoch') = '2026-11-01 05:30:00' FROM backup_runs WHERE id = {id}"));
    }

    [Fact]
    public async Task OrderingAndRangesFollowTheInstantAcrossOffsetsAndDaylightSavingBoundaries()
    {
        await using var database = await TestDatabase.CreateAsync();
        var instants = new[]
        {
            new DateTimeOffset(2026, 11, 1, 1, 30, 0, NewYorkWinter),
            new DateTimeOffset(2026, 11, 1, 1, 30, 0, NewYorkSummer),
            new DateTimeOffset(2026, 3, 29, 1, 59, 59, 999, BerlinWinter),
            new DateTimeOffset(2026, 3, 29, 3, 0, 0, BerlinSummer),
            new DateTimeOffset(2026, 3, 29, 3, 30, 0, Istanbul),
            new DateTimeOffset(2026, 3, 28, 20, 15, 0, NewYorkSummer),
            new DateTimeOffset(2026, 11, 1, 9, 0, 0, Istanbul),
        };
        foreach (var instant in instants.Reverse())
        {
            await database.History.AppendAsync(Samples.Run("erp", instant), Ct);
        }

        var all = await database.History.QueryAsync(new RunHistoryQuery(), Ct);
        var aroundBerlinSwitch = await database.History.QueryAsync(
            new RunHistoryQuery
            {
                FromUtc = new DateTimeOffset(2026, 3, 29, 2, 30, 0, BerlinSummer),
                ToUtc = new DateTimeOffset(2026, 3, 29, 3, 0, 0, BerlinSummer),
            },
            Ct);
        var newYorkRepeatedHour = await database.History.QueryAsync(
            new RunHistoryQuery
            {
                FromUtc = new DateTimeOffset(2026, 11, 1, 1, 0, 0, NewYorkWinter),
                ToUtc = new DateTimeOffset(2026, 11, 1, 7, 0, 0, TimeSpan.Zero),
            },
            Ct);

        Assert.Equal(
            instants.OrderByDescending(i => i.UtcTicks).Select(i => i.ToUniversalTime()),
            all.Items.Select(e => e.Report.StartedUtc));
        Assert.Equal(
            [new DateTimeOffset(2026, 3, 29, 0, 59, 59, 999, TimeSpan.Zero), new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.Zero)],
            aroundBerlinSwitch.Items.Select(e => e.Report.StartedUtc));
        Assert.Equal(
            [new DateTimeOffset(2026, 11, 1, 6, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 1, 6, 0, 0, TimeSpan.Zero)],
            newYorkRepeatedHour.Items.Select(e => e.Report.StartedUtc));
        Assert.All(all.Items, e => Assert.Equal(TimeSpan.Zero, e.Report.StartedUtc.Offset));
    }

    [Fact]
    public async Task AuditTimeRangesUseTheSameRepresentation()
    {
        await using var database = await TestDatabase.CreateAsync();
        database.Time.Set(new DateTimeOffset(2026, 10, 25, 2, 30, 0, BerlinSummer));
        await database.Audit.AppendAsync(Samples.Audit("core.first"), Ct);
        database.Time.Set(new DateTimeOffset(2026, 10, 25, 2, 30, 0, BerlinWinter));
        await database.Audit.AppendAsync(Samples.Audit("core.second"), Ct);

        var firstHalf = await database.Audit.QueryAsync(
            new AuditQuery { ToUtc = new DateTimeOffset(2026, 10, 25, 1, 0, 0, TimeSpan.Zero) },
            Ct);

        Assert.Equal("core.first", Assert.Single(firstHalf.Items).Action);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), firstHalf.Items[0].OccurredUtc);
    }

    [Fact]
    public async Task RunTriggersAndOutcomesAreStoredAsStableNames()
    {
        await using var database = await TestDatabase.CreateAsync();

        await database.History.AppendAsync(Samples.Run("erp", TestDatabase.Start, RunTrigger.Scheduled) with { Cancelled = true }, Ct);

        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM backup_runs WHERE trigger = 'scheduled' AND outcome = 'cancelled'"));
    }
}
