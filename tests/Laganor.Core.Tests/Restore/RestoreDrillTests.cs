using Laganor.Core.Jobs;
using Laganor.Core.Restore;
using Xunit;

namespace Laganor.Core.Tests.Restore;

public sealed class RestoreDrillTests
{
    private static readonly DateTimeOffset Monday = new(2026, 12, 7, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OneAtATimePicksTheDatabaseNeverProvenFirstThenTheLongestAgo()
    {
        var plan = new RestoreDrillPlan();
        var restorable = new[] { "sales", "erp", "hr" };
        var proven = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal)
        {
            ["erp"] = Monday.AddDays(-7),
            ["sales"] = Monday.AddDays(-14),
        };

        Assert.Equal(["hr"], RestoreDrillPlanner.Choose(plan, restorable, proven));

        proven["hr"] = Monday;
        Assert.Equal(["sales"], RestoreDrillPlanner.Choose(plan, restorable, proven));
    }

    [Fact]
    public void OneAtATimeBreaksTiesByName()
    {
        var plan = new RestoreDrillPlan();

        Assert.Equal(["Alpha"], RestoreDrillPlanner.Choose(plan, ["beta", "Alpha"], new Dictionary<string, DateTimeOffset>()));
    }

    [Fact]
    public void OneAtATimeWithNothingRestorableChoosesNothing()
        => Assert.Empty(RestoreDrillPlanner.Choose(new RestoreDrillPlan(), [], new Dictionary<string, DateTimeOffset>()));

    [Fact]
    public void AllTakesEveryRestorableDatabaseAndChosenTakesTheListEvenIfNotRestorable()
    {
        var restorable = new[] { "sales", "erp" };

        Assert.Equal(["erp", "sales"], RestoreDrillPlanner.Choose(new RestoreDrillPlan { Selection = DrillSelection.All }, restorable, new Dictionary<string, DateTimeOffset>()));
        Assert.Equal(["gone", "sales"], RestoreDrillPlanner.Choose(new RestoreDrillPlan { Selection = DrillSelection.Chosen, Databases = ["sales", "gone"] }, restorable, new Dictionary<string, DateTimeOffset>()));
    }

    [Fact]
    public void TheDrillCopyIsNamedAfterTheDatabaseOrAStableHashWhenThatNameIsNotValid()
    {
        Assert.Equal("erp_laganor_drill", RestoreDrillPlanner.DrillDatabaseName("erp", _ => true));

        var hashed = RestoreDrillPlanner.DrillDatabaseName(new string('x', 60), name => name.Length <= 63);
        Assert.StartsWith(RestoreDrillPlanner.HashedPrefix, hashed, StringComparison.Ordinal);
        Assert.Equal(RestoreDrillPlanner.HashedPrefix.Length + 12, hashed.Length);
        Assert.Equal(hashed, RestoreDrillPlanner.DrillDatabaseName(new string('x', 60), name => name.Length <= 63));
        Assert.NotEqual(hashed, RestoreDrillPlanner.DrillDatabaseName(new string('y', 60), name => name.Length <= 63));
    }

    [Theory]
    [InlineData(new[] { "passed", "passed" }, "succeeded")]
    [InlineData(new[] { "passed", "failed" }, "completed-with-errors")]
    [InlineData(new[] { "passed", "skipped" }, "completed-with-errors")]
    [InlineData(new[] { "timed-out" }, "failed")]
    [InlineData(new[] { "failed", "not-reached" }, "failed")]
    [InlineData(new[] { "passed", "cancelled", "not-reached" }, "cancelled")]
    [InlineData(new string[0], "failed")]
    public void TheRunOutcomeMatchesWhatWasAchieved(string[] items, string expected)
        => Assert.Equal(expected, RestoreDrillPlanner.Outcome(items));

    [Fact]
    public void TheDefaultPlanIsOffWeeklyOnSundayAtFourOneAtATimeWithACheckAndFourHours()
    {
        var plan = new RestoreDrillPlan();

        Assert.False(plan.Enabled);
        Assert.Equal(ScheduleRepeat.OnDays, plan.Schedule.Repeat);
        Assert.Equal([DayOfWeek.Sunday], plan.Schedule.Days);
        Assert.Equal(new TimeOnly(4, 0), plan.Schedule.At);
        Assert.Equal(DrillSelection.OneAtATime, plan.Selection);
        Assert.True(plan.Check);
        Assert.Equal(4, plan.MaxHours);
        Assert.Equal(DrillNotify.Failures, plan.Notify);
        Assert.Null(plan.TargetSourceId);
        Assert.Empty(plan.Validate());
    }

    [Fact]
    public void ValidationNamesEveryBadField()
    {
        var plan = new RestoreDrillPlan
        {
            Selection = DrillSelection.Chosen,
            MaxHours = 25,
            Schedule = new JobSchedule { Days = [] },
        };

        Assert.Equal(["schedule.days", "maxHours", "databases"], plan.Validate());
        Assert.Equal(["maxHours"], new RestoreDrillPlan { MaxHours = 0 }.Validate());
        Assert.Equal(["databases"], new RestoreDrillPlan { Databases = ["a", "a"] }.Validate());
    }
}
