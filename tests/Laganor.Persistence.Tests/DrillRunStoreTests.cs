using Laganor.Core.Jobs;
using Laganor.Core.Restore;
using Laganor.Persistence.Restores;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class DrillRunStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DrillRunRecord Run(string source, DateTimeOffset started) => new()
    {
        SourceId = source,
        SourceName = "Server " + source,
        Trigger = DrillTriggers.Schedule,
        StartedBy = "schedule",
        StartedUtc = started,
        Settings = new DrillRunSettings { TargetSourceId = source, TargetSourceName = "Server " + source, Selection = "one-at-a-time", Check = true, MaxHours = 4 },
        Items = [new DrillRunItem { Database = "Sales", DrillDatabase = "Sales_laganor_drill" }],
    };

    [Fact]
    public async Task ARunIsStartedUpdatedFinishedAndListedNewestFirst()
    {
        await using var database = await TestDatabase.CreateAsync();
        var store = database.Provider.GetRequiredService<IDrillRunStore>();

        var first = await store.StartAsync(Run("erp", TestDatabase.Start), Ct);
        var second = await store.StartAsync(Run("erp", TestDatabase.Start.AddDays(7)), Ct);
        await store.StartAsync(Run("other", TestDatabase.Start.AddDays(8)), Ct);
        await store.SaveItemsAsync(first.Id, [new DrillRunItem { Database = "Sales", DrillDatabase = "Sales_laganor_drill", RestoreRunId = 5, Outcome = "running" }], Ct);
        var finished = await store.FinishAsync(
            first.Id,
            RestoreDrillOutcomes.CompletedWithErrors,
            null,
            [
                new DrillRunItem { Database = "Sales", DrillDatabase = "Sales_laganor_drill", RestoreRunId = 5, Outcome = RestoreDrillOutcomes.ItemPassed, Acknowledged = ["target-disk-space"] },
                new DrillRunItem { Database = "Stock", Outcome = RestoreDrillOutcomes.ItemSkipped, ErrorCode = RestoreDrillCodes.NameTaken },
            ],
            TestDatabase.Start.AddMinutes(30),
            Ct);

        Assert.NotNull(finished);
        var read = await store.GetAsync(first.Id, Ct);
        Assert.NotNull(read);
        Assert.Equal(RestoreDrillOutcomes.CompletedWithErrors, read.Outcome);
        Assert.Equal(TestDatabase.Start.AddMinutes(30), read.FinishedUtc);
        Assert.Equal(2, read.Items.Count);
        Assert.Equal(5, read.Items[0].RestoreRunId);
        Assert.Equal(["target-disk-space"], read.Items[0].Acknowledged);
        Assert.Equal(RestoreDrillCodes.NameTaken, read.Items[1].ErrorCode);
        Assert.True(read.Settings.Check);
        Assert.Equal(4, read.Settings.MaxHours);

        var page = await store.ListForSourceAsync("erp", 0, 10, Ct);
        Assert.Equal(2, page.TotalCount);
        Assert.Equal([second.Id, first.Id], page.Items.Select(r => r.Id));
    }

    [Fact]
    public async Task RunsStillRunningAtStartAreMarkedFailed()
    {
        await using var database = await TestDatabase.CreateAsync();
        var store = database.Provider.GetRequiredService<IDrillRunStore>();
        var run = await store.StartAsync(Run("erp", TestDatabase.Start), Ct);

        Assert.Equal(1, await store.MarkInterruptedAsync(RestoreCodes.Interrupted, TestDatabase.Start.AddHours(1), Ct));

        var read = await store.GetAsync(run.Id, Ct);
        Assert.Equal(RestoreDrillOutcomes.Failed, read!.Outcome);
        Assert.Equal(RestoreCodes.Interrupted, read.ErrorCode);
        Assert.Equal(0, await store.MarkInterruptedAsync(RestoreCodes.Interrupted, TestDatabase.Start.AddHours(2), Ct));
    }

    [Fact]
    public async Task TheDrillPlanIsStoredWithTheSource()
    {
        await using var database = await TestDatabase.CreateAsync();
        var profile = Samples.Profile("erp");
        profile.Drill = new RestoreDrillPlan
        {
            Enabled = true,
            Schedule = new JobSchedule { Repeat = ScheduleRepeat.OnDays, Days = [DayOfWeek.Saturday], At = new TimeOnly(2, 30) },
            Selection = DrillSelection.Chosen,
            Databases = ["Sales"],
            TargetSourceId = "test-server",
            Check = false,
            MaxHours = 6,
            Notify = DrillNotify.Always,
        };

        await database.Profiles.CreateAsync(profile, Ct);
        var read = (await database.Profiles.GetAsync("erp", Ct))!.Profile.Drill;

        Assert.NotNull(read);
        Assert.True(read.Enabled);
        Assert.Equal([DayOfWeek.Saturday], read.Schedule.Days);
        Assert.Equal(new TimeOnly(2, 30), read.Schedule.At);
        Assert.Equal(DrillSelection.Chosen, read.Selection);
        Assert.Equal(["Sales"], read.Databases);
        Assert.Equal("test-server", read.TargetSourceId);
        Assert.False(read.Check);
        Assert.Equal(6, read.MaxHours);
        Assert.Equal(DrillNotify.Always, read.Notify);
    }

    [Fact]
    public async Task AnInvalidDrillPlanIsRefusedWithItsFields()
    {
        await using var database = await TestDatabase.CreateAsync();
        var profile = Samples.Profile("erp");
        profile.Drill = new RestoreDrillPlan { MaxHours = 30, TargetSourceId = "Not Valid" };

        var ex = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Profiles.CreateAsync(profile, Ct));

        Assert.Contains(ex.Errors, e => e.Field == "drill.maxHours");
        Assert.Contains(ex.Errors, e => e.Field == "drill.targetSourceId");
    }

    [Fact]
    public async Task ProofPerDatabaseAndTheLatestRunOnATargetAreRead()
    {
        await using var database = await TestDatabase.CreateAsync();
        var runs = database.Provider.GetRequiredService<IRestoreRunStore>();
        async Task<RestoreRunRecord> Restore(string db, string target, DateTimeOffset at, string outcome, string? condition)
        {
            var started = await runs.StartAsync(
                new RestoreRunRecord
                {
                    SourceId = "erp",
                    SourceName = "ERP",
                    EngineId = "sqlserver",
                    Database = db,
                    TargetSourceId = "erp",
                    TargetSourceName = "ERP",
                    TargetDatabase = target,
                    Mode = "new-database",
                    PointKind = "latest",
                    Drill = true,
                    Placement = "server-default",
                    StartedBy = "schedule",
                    StartedUtc = at,
                },
                Ct);
            return (await runs.FinishAsync(started.Id, new RestoreRunFinish { Outcome = outcome, Condition = condition, FinishedUtc = at.AddMinutes(5) }, Ct))!;
        }

        await Restore("Sales", "Sales_laganor_drill", TestDatabase.Start, RestoreRunOutcomes.Succeeded, "drill-removed");
        await Restore("Sales", "Sales_laganor_drill", TestDatabase.Start.AddDays(7), RestoreRunOutcomes.Succeeded, "drill-removed");
        await Restore("Stock", "Stock_laganor_drill", TestDatabase.Start.AddDays(1), RestoreRunOutcomes.Failed, "drill-left");

        var proven = await runs.LastProvenAsync("erp", Ct);
        Assert.Equal(TestDatabase.Start.AddDays(7).AddMinutes(5), proven["Sales"]);
        Assert.False(proven.ContainsKey("Stock"));

        var latest = await runs.LatestOnTargetAsync("erp", "Stock_laganor_drill", Ct);
        Assert.Equal("drill-left", latest!.Condition);
        Assert.Null(await runs.LatestOnTargetAsync("erp", "Nothing", Ct));
    }
}
