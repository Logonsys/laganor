namespace Laganor.Core.Restore;

public enum RestoreCheckStatus
{
    Ok,
    Info,
    Warning,
    Failure,
}

public static class RestoreCheckCodes
{
    public const string DataLoss = "data-loss";
    public const string Download = "download";
    public const string Staging = "staging";
    public const string Key = "key";
    public const string Permissions = "permissions";
    public const string ConsistencyCheck = "consistency-check";
    public const string TargetDisk = "target-disk";
    public const string Sessions = "sessions";
    public const string LogChain = "log-chain";
    public const string RestoringState = "restoring-state";
    public const string Duration = "duration";
}

public static class RestoreCheckVariants
{
    public const string Point = "point";
    public const string Replace = "replace";
    public const string Unknown = "unknown";
    public const string Unencrypted = "unencrypted";
    public const string Available = "available";
    public const string Missing = "missing";
    public const string Unreachable = "unreachable";
    public const string Create = "create";
    public const string Denied = "denied";
    public const string Blocked = "blocked";
    public const string Unreadable = "unreadable";
    public const string Enough = "enough";
    public const string Tight = "tight";
    public const string TooSmall = "too-small";
    public const string Restart = "restart";
    public const string Estimate = "estimate";
    public const string Partial = "partial";
    public const string NoBasis = "no-basis";
    public const string FreeOnly = "free-only";
    public const string ServerReads = "server-reads";
}

public sealed record RestoreRateBasis(bool Drill, string Database, DateTimeOffset FinishedUtc);

public sealed record RestoreRates(double? DownloadBytesPerSecond, double? RestoreBytesPerSecond, double? CheckBytesPerSecond, RestoreRateBasis? Basis)
{
    public static RestoreRates None { get; } = new(null, null, null, null);
}

public sealed record RestoreKeyState(string KeyId, bool Available);

public sealed record RestoreCheck(string Code, RestoreCheckStatus Status, string Variant)
{
    public long? NeededBytes { get; init; }

    public long? FreeBytes { get; init; }

    public string? Path { get; init; }

    public int? Files { get; init; }

    public IReadOnlyList<RestoreDownload> Downloads { get; init; } = [];

    public DateTimeOffset? PointUtc { get; init; }

    public string? Database { get; init; }

    public string? Server { get; init; }

    public string? Login { get; init; }

    public string? ReasonCode { get; init; }

    public string? Detail { get; init; }

    public IReadOnlyList<RestoreKeyState> Keys { get; init; } = [];

    public int? Sessions { get; init; }

    public double? Seconds { get; init; }

    public double? DownloadSeconds { get; init; }

    public double? RestoreSeconds { get; init; }

    public double? CheckSeconds { get; init; }

    public RestoreRateBasis? Basis { get; init; }

    public bool Blocks => Status == RestoreCheckStatus.Failure;

    public bool NeedsAcknowledgement => Status == RestoreCheckStatus.Warning;
}

public sealed record RestoreChecklistInput
{
    public required RestorePlanning Planning { get; init; }

    public required string Database { get; init; }

    public required string TargetDatabase { get; init; }

    public required string TargetServer { get; init; }

    public RestoreMode Mode { get; init; }

    public bool Check { get; init; }

    public bool Drill { get; init; }

    public bool LeaveRestoring { get; init; }

    public required RestoreTargetFacts Facts { get; init; }

    public long? StagingFreeBytes { get; init; }

    public long? WorkBytes { get; init; }

    public long ServerReadBytes { get; init; }

    public bool ServerReadsAll { get; init; }

    public IReadOnlySet<string> AvailableKeys { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public long? DatabaseBytes { get; init; }

    public bool ReportsDiskSpace { get; init; }

    public string? DiskSpaceReason { get; init; }

    public RestoreRates Rates { get; init; } = RestoreRates.None;

    public bool ReplacesBackedUpDatabase { get; init; }
}

public static class RestoreChecklist
{
    public const double TightStagingShare = 0.75;
    public const double TightDiskShare = 0.8;

    public static IReadOnlyList<RestoreCheck> Evaluate(RestoreChecklistInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var plan = input.Planning.Plan ?? throw new ArgumentException("The checklist needs a resolved restore plan.", nameof(input));
        var rows = new List<RestoreCheck>
        {
            new(RestoreCheckCodes.DataLoss, input.Mode == RestoreMode.Replace ? RestoreCheckStatus.Warning : RestoreCheckStatus.Info, input.Mode == RestoreMode.Replace ? RestoreCheckVariants.Replace : RestoreCheckVariants.Point)
            {
                PointUtc = plan.PointUtc,
                Database = input.Database,
                Server = input.TargetServer,
                Path = input.TargetDatabase,
            },
            new(RestoreCheckCodes.Download, RestoreCheckStatus.Info, input.ServerReadsAll ? RestoreCheckVariants.ServerReads : RestoreCheckVariants.Point)
            {
                NeededBytes = input.Planning.DownloadBytes,
                Files = input.Planning.Files,
                Downloads = input.Planning.Downloads,
            },
            input.ServerReadsAll && (input.WorkBytes ?? 0) == 0
                ? new RestoreCheck(RestoreCheckCodes.Staging, RestoreCheckStatus.Ok, RestoreCheckVariants.ServerReads) { NeededBytes = 0 }
                : Staging(Math.Max(0, plan.LocalBytes - input.ServerReadBytes) + (input.WorkBytes ?? 0), input.StagingFreeBytes),
            Keys(plan, input.AvailableKeys),
            Permissions(input),
        };
        if (input.Check && !input.LeaveRestoring && input.Facts is { CanRestore: true, CanCheckCopy: false })
        {
            rows.Add(new RestoreCheck(RestoreCheckCodes.ConsistencyCheck, input.Drill ? RestoreCheckStatus.Failure : RestoreCheckStatus.Info, input.Drill ? RestoreCheckVariants.Blocked : RestoreCheckVariants.Denied)
            {
                Login = input.Facts.LoginName,
                Server = input.TargetServer,
                Database = input.TargetDatabase,
                ReasonCode = RestoreCodes.CheckNotPermitted,
            });
        }

        if (input.Facts.Reachable && input.Facts.MissingFolder is null)
        {
            rows.Add(Disk(input));
        }

        if (input.Mode == RestoreMode.Replace && input.Facts.OtherSessions is > 0 and var sessions)
        {
            rows.Add(new RestoreCheck(RestoreCheckCodes.Sessions, RestoreCheckStatus.Warning, RestoreCheckVariants.Replace)
            {
                Sessions = sessions,
                Database = input.TargetDatabase,
            });
        }

        if (input.ReplacesBackedUpDatabase)
        {
            rows.Add(new RestoreCheck(RestoreCheckCodes.LogChain, RestoreCheckStatus.Warning, RestoreCheckVariants.Restart) { Database = input.TargetDatabase });
        }

        if (input.LeaveRestoring)
        {
            rows.Add(new RestoreCheck(RestoreCheckCodes.RestoringState, RestoreCheckStatus.Info, RestoreCheckVariants.Point) { Database = input.TargetDatabase });
        }

        rows.Add(Duration(input, plan.PlaintextBytes));
        return rows;
    }

    public static RestoreCheck Staging(long needed, long? free)
    {
        if (free is not { } available)
        {
            return new RestoreCheck(RestoreCheckCodes.Staging, RestoreCheckStatus.Warning, RestoreCheckVariants.Unreadable) { NeededBytes = needed };
        }

        var status = needed > available ? RestoreCheckStatus.Failure
            : needed > available * TightStagingShare ? RestoreCheckStatus.Warning
            : RestoreCheckStatus.Ok;
        var variant = status switch
        {
            RestoreCheckStatus.Failure => RestoreCheckVariants.TooSmall,
            RestoreCheckStatus.Warning => RestoreCheckVariants.Tight,
            _ => RestoreCheckVariants.Enough,
        };
        return new RestoreCheck(RestoreCheckCodes.Staging, status, variant) { NeededBytes = needed, FreeBytes = available };
    }

    private static RestoreCheck Keys(Chains.RestorePlan plan, IReadOnlySet<string> available)
    {
        var keys = plan.Steps
            .Where(s => s.Artifact.Encrypted && !string.IsNullOrEmpty(s.Artifact.KeyId))
            .Select(s => s.Artifact.KeyId!)
            .Distinct(StringComparer.Ordinal)
            .Select(k => new RestoreKeyState(k, available.Contains(k)))
            .ToList();
        if (keys.Count == 0)
        {
            return new RestoreCheck(RestoreCheckCodes.Key, RestoreCheckStatus.Ok, RestoreCheckVariants.Unencrypted);
        }

        var missing = keys.Any(k => !k.Available);
        return new RestoreCheck(RestoreCheckCodes.Key, missing ? RestoreCheckStatus.Failure : RestoreCheckStatus.Ok, missing ? RestoreCheckVariants.Missing : RestoreCheckVariants.Available)
        {
            Keys = keys,
        };
    }

    private static RestoreCheck Permissions(RestoreChecklistInput input)
    {
        var facts = input.Facts;
        if (!facts.Reachable)
        {
            return new RestoreCheck(RestoreCheckCodes.Permissions, RestoreCheckStatus.Failure, RestoreCheckVariants.Unreachable)
            {
                Server = input.TargetServer,
                ReasonCode = facts.FailureCode ?? RestoreCodes.TargetUnreachable,
                Detail = facts.FailureDetail,
            };
        }

        var variant = input.Mode == RestoreMode.Replace ? RestoreCheckVariants.Replace : RestoreCheckVariants.Create;
        var leavesCopy = input is { Drill: true, Mode: RestoreMode.NewDatabase } && facts.CanRemoveCopy == false;
        return facts.CanRestore && !leavesCopy
            ? new RestoreCheck(RestoreCheckCodes.Permissions, RestoreCheckStatus.Ok, variant) { Login = facts.LoginName, Server = input.TargetServer, Database = input.TargetDatabase }
            : new RestoreCheck(RestoreCheckCodes.Permissions, RestoreCheckStatus.Failure, RestoreCheckVariants.Denied)
            {
                Login = facts.LoginName,
                Server = input.TargetServer,
                Database = input.TargetDatabase,
                ReasonCode = facts.PermissionCode ?? (facts.CanRestore ? RestoreCodes.RemovalNotPermitted : RestoreCodes.PermissionMissing),
                Path = variant,
            };
    }

    private static RestoreCheck Disk(RestoreChecklistInput input)
    {
        if (!input.ReportsDiskSpace)
        {
            return new RestoreCheck(RestoreCheckCodes.TargetDisk, RestoreCheckStatus.Info, RestoreCheckVariants.Unknown) { ReasonCode = input.DiskSpaceReason };
        }

        if (input.Facts.DiskFreeBytes is not { } free)
        {
            return new RestoreCheck(RestoreCheckCodes.TargetDisk, RestoreCheckStatus.Info, RestoreCheckVariants.Unreadable) { Path = input.Facts.DiskPath };
        }

        if (input.Mode == RestoreMode.Replace || input.DatabaseBytes is not { } needed)
        {
            return new RestoreCheck(RestoreCheckCodes.TargetDisk, RestoreCheckStatus.Info, input.Mode == RestoreMode.Replace ? RestoreCheckVariants.Replace : RestoreCheckVariants.FreeOnly)
            {
                FreeBytes = free,
                Path = input.Facts.DiskPath,
                Database = input.TargetDatabase,
            };
        }

        var status = needed > free ? RestoreCheckStatus.Failure
            : needed > free * TightDiskShare ? RestoreCheckStatus.Warning
            : RestoreCheckStatus.Ok;
        var variant = status switch
        {
            RestoreCheckStatus.Failure => RestoreCheckVariants.TooSmall,
            RestoreCheckStatus.Warning => RestoreCheckVariants.Tight,
            _ => RestoreCheckVariants.Enough,
        };
        return new RestoreCheck(RestoreCheckCodes.TargetDisk, status, variant) { NeededBytes = needed, FreeBytes = free, Path = input.Facts.DiskPath };
    }

    public static RestoreCheck Duration(RestoreChecklistInput input, long plaintextBytes)
    {
        ArgumentNullException.ThrowIfNull(input);
        var rates = input.Rates;
        if (rates.Basis is null || rates.RestoreBytesPerSecond is not > 0)
        {
            return new RestoreCheck(RestoreCheckCodes.Duration, RestoreCheckStatus.Info, RestoreCheckVariants.NoBasis);
        }

        double? download = rates.DownloadBytesPerSecond is > 0 and var d ? input.Planning.DownloadBytes / d : null;
        var restore = plaintextBytes / rates.RestoreBytesPerSecond.Value;
        double? check = !input.Check ? 0
            : rates.CheckBytesPerSecond is > 0 and var c && input.DatabaseBytes is { } size ? size / c
            : null;
        var complete = download is not null && check is not null;
        return new RestoreCheck(RestoreCheckCodes.Duration, RestoreCheckStatus.Info, complete ? RestoreCheckVariants.Estimate : RestoreCheckVariants.Partial)
        {
            Seconds = complete ? download!.Value + restore + check!.Value : null,
            DownloadSeconds = download,
            RestoreSeconds = restore,
            CheckSeconds = input.Check ? check : null,
            Basis = rates.Basis,
        };
    }
}
