using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Jobs;

namespace Laganor.Core.Restore;

public enum DrillSelection
{
    OneAtATime,
    All,
    Chosen,
}

public enum DrillNotify
{
    Failures,
    Always,
}

public sealed class RestoreDrillPlan
{
    public const int MinHours = 1;
    public const int MaxHoursLimit = 24;
    public const int DefaultHours = 4;
    public const int MaxDatabases = 1000;

    public bool Enabled { get; set; }

    public JobSchedule Schedule { get; set; } = DefaultSchedule();

    public DrillSelection Selection { get; set; } = DrillSelection.OneAtATime;

    public List<string> Databases { get; set; } = [];

    public string? TargetSourceId { get; set; }

    public bool Check { get; set; } = true;

    public int MaxHours { get; set; } = DefaultHours;

    public DrillNotify Notify { get; set; } = DrillNotify.Failures;

    public static JobSchedule DefaultSchedule() => new() { Repeat = ScheduleRepeat.OnDays, Days = [DayOfWeek.Sunday], At = new TimeOnly(4, 0) };

    public RestoreDrillPlan Clone() => new()
    {
        Enabled = Enabled,
        Schedule = Schedule.Clone(),
        Selection = Selection,
        Databases = [.. Databases],
        TargetSourceId = TargetSourceId,
        Check = Check,
        MaxHours = MaxHours,
        Notify = Notify,
    };

    public IEnumerable<string> Validate()
    {
        foreach (var field in Schedule.Validate())
        {
            yield return "schedule." + field;
        }

        if (!Enum.IsDefined(Selection))
        {
            yield return "selection";
        }

        if (!Enum.IsDefined(Notify))
        {
            yield return "notify";
        }

        if (MaxHours is < MinHours or > MaxHoursLimit)
        {
            yield return "maxHours";
        }

        if (Databases.Count > MaxDatabases || Databases.Any(string.IsNullOrWhiteSpace) || Databases.Distinct(StringComparer.Ordinal).Count() != Databases.Count)
        {
            yield return "databases";
        }
        else if (Selection == DrillSelection.Chosen && Databases.Count == 0)
        {
            yield return "databases";
        }
    }
}

public static class RestoreDrillOutcomes
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string CompletedWithErrors = "completed-with-errors";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public const string ItemPassed = "passed";
    public const string ItemFailed = "failed";
    public const string ItemSkipped = "skipped";
    public const string ItemTimedOut = "timed-out";
    public const string ItemCancelled = "cancelled";
    public const string ItemNotReached = "not-reached";
}

public static class RestoreDrillCodes
{
    public const string NothingToDrill = "core.drill-nothing-to-drill";
    public const string DatabaseNotRestorable = "core.drill-database-not-restorable";
    public const string NameTaken = "core.drill-name-taken";
    public const string TimedOut = "core.drill-timed-out";
    public const string Blocked = "core.drill-blocked";
    public const string TargetMissing = "core.drill-target-missing";
    public const string AlreadyRunning = "core.drill-already-running";

    public static IReadOnlyList<string> All { get; } = [NothingToDrill, DatabaseNotRestorable, NameTaken, TimedOut, Blocked, TargetMissing, AlreadyRunning];
}

public static class RestoreDrillPlanner
{
    public const string NameSuffix = "_laganor_drill";
    public const string HashedPrefix = "laganor_drill_";

    public static IReadOnlyList<string> Choose(RestoreDrillPlan plan, IReadOnlyCollection<string> restorable, IReadOnlyDictionary<string, DateTimeOffset> lastProven)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(restorable);
        ArgumentNullException.ThrowIfNull(lastProven);
        var ordered = restorable.Order(StringComparer.OrdinalIgnoreCase).ToList();
        return plan.Selection switch
        {
            DrillSelection.All => ordered,
            DrillSelection.Chosen => [.. plan.Databases.Order(StringComparer.OrdinalIgnoreCase)],
            _ => ordered.Count == 0
                ? []
                :
                [
                    ordered
                        .OrderBy(d => lastProven.TryGetValue(d, out var at) ? at : DateTimeOffset.MinValue)
                        .ThenBy(d => d, StringComparer.OrdinalIgnoreCase)
                        .First(),
                ],
        };
    }

    public static string DrillDatabaseName(string database, Func<string, bool> isValid)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(isValid);
        var plain = database + NameSuffix;
        if (isValid(plain))
        {
            return plain;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(database)))[..12];
        return HashedPrefix + hash;
    }

    public static string Outcome(IReadOnlyCollection<string> itemOutcomes)
    {
        ArgumentNullException.ThrowIfNull(itemOutcomes);
        if (itemOutcomes.Count == 0)
        {
            return RestoreDrillOutcomes.Failed;
        }

        var passed = itemOutcomes.Count(o => o == RestoreDrillOutcomes.ItemPassed);
        if (passed == itemOutcomes.Count)
        {
            return RestoreDrillOutcomes.Succeeded;
        }

        if (itemOutcomes.Any(o => o == RestoreDrillOutcomes.ItemCancelled))
        {
            return RestoreDrillOutcomes.Cancelled;
        }

        return passed > 0 ? RestoreDrillOutcomes.CompletedWithErrors : RestoreDrillOutcomes.Failed;
    }
}
