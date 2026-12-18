using System.Globalization;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Scheduling;
using Laganor.Core.Storage;

namespace Laganor.Server.Api;

public static class PlanDtos
{
    public static SchedulePlanDto From(string sourceId, PlanInput input, SchedulePlan plan, bool unsaved)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(plan);
        var engineId = input.Source.Engine;
        return new SchedulePlanDto(
            sourceId,
            input.NowUtc,
            ScheduleHelper.IanaIdOf(input.Zone),
            unsaved,
            Week(plan.Week),
            [.. plan.Keep.Select(k => new JobKeepDto(k.JobId, [.. k.Targets.Select(Keep)]))],
            Give(plan.Give, engineId));
    }

    private static WeekPlanDto Week(WeekPlan week) => new(
        week.FromUtc,
        week.ToUtc,
        [.. week.Lanes.Select(Lane)],
        [.. week.Window.Select(w => new TimeRangeDto(w.Start, w.End))],
        [.. week.OtherSources.Select(Lane)],
        [.. week.Fulls.Select(f => new FullJobFactsDto(
            f.JobId,
            f.JobName,
            Time(f.TypicalStart),
            Time(f.TypicalEnd),
            f.MarginBeforeWindowCloses?.TotalMinutes,
            f.StartsInsideWindow,
            f.EndsInsideWindow))],
        [.. week.SharedStaging.Select(s => new StagingUseDto(s.SourceId, s.SourceName, s.JobId, s.JobName, Time(s.TypicalStart)!, Time(s.TypicalEnd)))],
        [.. week.Overlaps.Select(o => new LaneOverlapDto(o.JobId, o.JobName, o.OtherSourceId, o.OtherSourceName, o.OtherJobId, o.OtherJobName, o.StartUtc, o.EndUtc))]);

    private static WeekLaneDto Lane(WeekLane lane) => new(
        lane.SourceId,
        lane.SourceName,
        lane.JobId,
        lane.JobName,
        lane.Kind,
        lane.Starts,
        lane.AverageDuration?.TotalSeconds,
        lane.RunsAveraged,
        lane.DurationBasis);

    private static TargetKeepDto Keep(TargetKeepPlan target) => new(
        target.TargetId,
        target.TargetName,
        target.Kind,
        target.TargetEnabled,
        target.UsedByJob,
        target.WriteHere,
        StorageTargetEndpoints.RetentionDto(target.Policy),
        target.PolicySource,
        StorageTargetEndpoints.RetentionDto(target.TargetPolicy),
        Lock(target.Lock),
        target.StoredBytes,
        target.ProjectedBytes,
        target.ProjectionBasis,
        target.ProjectionBasis != PlanBasis.History,
        target.ProjectedRestorePoints,
        target.OldestPointUtc);

    private static LockDto Lock(StorageLockFacts? facts)
        => facts is null
            ? new LockDto(false, Name(StorageLockKind.None), null, null, false)
            : new LockDto(true, Name(facts.Kind), facts.Mode, facts.Days > 0 ? facts.Days : null, facts.Days > 0);

    private static GiveDto Give(GivePlan give, string engineId) => new(
        JobMapping.ObjectiveDto(give.Objective),
        [.. give.Databases.Select(d => Loss(d, engineId))],
        [.. give.Loss.Select(l => new LossGroupDto(l.WorstCaseLoss?.TotalSeconds, l.Databases))],
        [.. give.OutsideObjective.Select(d => Loss(d, engineId))],
        give.LongestRestore is { } longest ? new LongestRestoreDto(longest.Fulls, longest.Differentials, longest.Logs, longest.Database) : null,
        new RestoreDurationDto(null, null, ReasonDto.Of(JobCodes.NoRestoreDrill)),
        new RunsPerWeekDto(
            give.RunsPerWeek.GetValueOrDefault(BackupKind.Full),
            give.RunsPerWeek.GetValueOrDefault(BackupKind.Differential),
            give.RunsPerWeek.GetValueOrDefault(BackupKind.Log)),
        give.UploadBytesPerWeek,
        give.UploadBasis,
        give.UploadBasis != PlanBasis.History,
        [.. give.UploadByJob.Select(u => new JobUploadDto(u.JobId, u.JobName, u.Kind, u.Bytes, u.Basis, Math.Round(u.Share, 4)))],
        give.UnitsLive);

    private static DatabaseLossDto Loss(DatabaseLoss loss, string engineId)
        => new(loss.Database, loss.WorstCaseLoss?.TotalSeconds, loss.CoveredBy, loss.WithinObjective, ReasonDto.Of(loss.ReasonCode, null, engineId));

    private static string? Time(TimeOnly? time) => time?.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string Name(StorageLockKind kind) => System.Text.Json.JsonNamingPolicy.KebabCaseLower.ConvertName(kind.ToString());
}
