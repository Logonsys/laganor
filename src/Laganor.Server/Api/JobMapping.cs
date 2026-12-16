using System.Globalization;
using System.Text;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.Jobs;

namespace Laganor.Server.Api;

public static class JobMapping
{
    public static BackupJob Build(JobRequest request, BackupJob? current, IDatabaseEngine? engine, IReadOnlySet<string> knownTargets, string fieldPrefix = "")
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(knownTargets);
        var errors = new List<(string, string)>();
        var job = current?.Clone() ?? new BackupJob();
        job.Name = request.Name ?? job.Name;
        if (request.Kind is { } kind)
        {
            job.Kind = kind;
        }

        if (request.Unit is { } unit)
        {
            job.Unit = unit;
        }

        job.Enabled = request.Enabled ?? job.Enabled;
        if (request.Schedule is { } schedule)
        {
            job.Schedule = Schedule(schedule, current?.Schedule, fieldPrefix + "schedule", errors);
        }

        if (request.Scope is { } scope)
        {
            job.Scope = new JobScope
            {
                Mode = scope.Mode ?? job.Scope.Mode,
                Databases = scope.Databases is { } databases ? [.. databases.Select(d => d?.Trim() ?? "")] : [.. job.Scope.Databases],
            };
        }

        job.Parallelism = request.Parallelism ?? job.Parallelism;
        if (request.Rules is { } rules)
        {
            job.Rules = new JobRules
            {
                OnlyInWindow = rules.OnlyInWindow ?? job.Rules.OnlyInWindow,
                VerifyAfterBackup = rules.VerifyAfterBackup ?? job.Rules.VerifyAfterBackup,
                FullWhenChainBroken = rules.FullWhenChainBroken ?? job.Rules.FullWhenChainBroken,
                RunMissedStart = rules.RunMissedStart ?? job.Rules.RunMissedStart,
                CopyOnly = rules.CopyOnly ?? job.Rules.CopyOnly,
            };
        }

        if (request.Retry is { } retry)
        {
            job.Retry = new JobRetry
            {
                Attempts = retry.Attempts ?? job.Retry.Attempts,
                Delay = retry.DelayMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : job.Retry.Delay,
            };
        }

        if (request.ClearStopAfter == true)
        {
            job.StopAfter = null;
        }
        else if (request.StopAfterMinutes is { } stop)
        {
            job.StopAfter = TimeSpan.FromMinutes(stop);
        }

        if (request.ClearAlertAfter == true)
        {
            job.AlertAfter = null;
        }
        else if (request.AlertAfterMinutes is { } alert)
        {
            job.AlertAfter = TimeSpan.FromMinutes(alert);
        }

        if (request.Targets is { } targets)
        {
            job.Targets = [];
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                var id = target?.TargetId?.Trim() ?? "";
                if (!knownTargets.Contains(id))
                {
                    errors.Add(($"{fieldPrefix}targets[{i}].targetId", JobCodes.TargetUnknown));
                }

                StorageRetentionPolicy? retention = null;
                if (target?.Retention is { } policy)
                {
                    try
                    {
                        retention = StorageTargetEndpoints.Retention(policy);
                    }
                    catch (ApiException ex)
                    {
                        errors.AddRange(ex.Errors.Select(e => ($"{fieldPrefix}targets[{i}].{e.Field}", e.Code)));
                    }
                }

                job.Targets.Add(new JobTarget { TargetId = id, Enabled = target?.Enabled ?? true, Retention = retention });
            }
        }

        if (engine is not null)
        {
            var other = job.Unit == BackupUnit.Instance ? BackupUnit.Database : BackupUnit.Instance;
            if (!BackupJob.IsJobUnit(job.Unit))
            {
                errors.Add((fieldPrefix + "unit", JobCodes.UnitUnsupported));
            }
            else if (!engine.Capabilities.Supports(job.Kind, job.Unit) || (job.Kind != BackupKind.Full && engine.Chain is null))
            {
                var otherScopeWorks = engine.Capabilities.Supports(job.Kind, other) && (job.Kind == BackupKind.Full || engine.Chain is not null);
                errors.Add(otherScopeWorks ? (fieldPrefix + "unit", JobCodes.UnitUnsupported) : (fieldPrefix + "kind", JobCodes.KindUnsupported));
            }

            if (job.Rules.CopyOnly == true && !engine.Capabilities.SupportsCopyOnly)
            {
                errors.Add((fieldPrefix + "rules.copyOnly", JobCodes.CopyOnlyUnsupported));
            }
        }

        if (job.Rules.CopyOnly == true && job.Kind != BackupKind.Full)
        {
            errors.Add((fieldPrefix + "rules.copyOnly", JobCodes.CopyOnlyFullOnly));
        }

        errors.AddRange(BackupJobValidator.Validate(job)
            .Where(e => !string.Equals(e.Field, "id", StringComparison.Ordinal))
            .Select(e => (fieldPrefix + e.Field, e.Code)));
        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors.Distinct().ToList());
        }

        return job;
    }

    public static JobSchedule Schedule(JobScheduleRequest request, JobSchedule? current, string field, List<(string, string)> errors)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(errors);
        var schedule = current?.Clone() ?? new JobSchedule();
        schedule.Repeat = request.Repeat ?? schedule.Repeat;
        if (request.Days is { } days)
        {
            schedule.Days = [.. days];
        }

        if (request.At is { } at)
        {
            if (TryParseTime(at, out var time))
            {
                schedule.At = time;
            }
            else
            {
                errors.Add((field + ".at", ValidationCodes.InvalidFormat));
            }
        }

        if (request.Times is { } times)
        {
            var parsed = new List<TimeOnly>();
            for (var i = 0; i < times.Count; i++)
            {
                if (TryParseTime(times[i], out var time))
                {
                    parsed.Add(time);
                }
                else
                {
                    errors.Add((field + ".times[" + i.ToString(CultureInfo.InvariantCulture) + "]", ValidationCodes.InvalidFormat));
                }
            }

            schedule.Times = parsed;
            if (parsed.Count > 0)
            {
                schedule.At = parsed.Min();
            }
        }
        else if (request.At is not null || schedule.Repeat != ScheduleRepeat.OnDays)
        {
            schedule.Times = [];
        }

        schedule.Interval = request.Interval ?? schedule.Interval;
        schedule.Cron = request.Cron is { } cron ? cron.Trim() : schedule.Cron;
        if (schedule.Repeat != ScheduleRepeat.Cron)
        {
            schedule.Cron = request.Cron is null ? null : schedule.Cron;
        }

        foreach (var invalid in schedule.Validate())
        {
            errors.Add((field + "." + invalid, ValidationCodes.InvalidFormat));
        }

        return schedule;
    }

    public static bool TryParseTime(string? text, out TimeOnly time)
        => TimeOnly.TryParseExact(text?.Trim(), ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    public static string NewId(string? name, IEnumerable<string> existing)
    {
        var id = ServerProfile.MakeId(name, existing);
        return id.Length <= BackupJob.MaxIdLength ? id : id[..BackupJob.MaxIdLength].Trim('-');
    }

    public static JobScheduleDto ScheduleDto(JobSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return new JobScheduleDto(
            schedule.Repeat,
            [.. schedule.Days.OrderBy(d => ((int)d + 6) % 7)],
            schedule.At.ToString("HH:mm", CultureInfo.InvariantCulture),
            schedule.Interval,
            schedule.Cron,
            JobScheduleText.Canonical(schedule))
        {
            Times = schedule.Repeat == ScheduleRepeat.OnDays ? [.. schedule.DailyTimes.Select(t => t.ToString("HH:mm", CultureInfo.InvariantCulture))] : [],
        };
    }

    public static BackupWindowDto? WindowDto(BackupWindow? window)
        => window is null
            ? null
            : new BackupWindowDto(
                [.. window.Days.OrderBy(d => ((int)d + 6) % 7)],
                window.From.ToString("HH:mm", CultureInfo.InvariantCulture),
                window.To.ToString("HH:mm", CultureInfo.InvariantCulture));

    public static ObjectiveDto? ObjectiveDto(RecoveryObjective? objective)
        => objective is null ? null : new ObjectiveDto(objective.MaxDataLossMinutes, objective.MaxDowntimeMinutes);

    public static BackupWindow Window(BandwidthWindowRequest request, string field)
    {
        var parsed = StorageTargetEndpoints.Window(request, field);
        return new BackupWindow { Days = [.. parsed.Days], From = parsed.From, To = parsed.To };
    }

    public static RecoveryObjective? Objective(ObjectiveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new List<(string, string)>();
        foreach (var (field, value) in new[] { ("maxDataLossMinutes", request.MaxDataLossMinutes), ("maxDowntimeMinutes", request.MaxDowntimeMinutes) })
        {
            if (value is < 1 or > RecoveryObjective.MaxMinutes)
            {
                errors.Add(("objective." + field, ValidationCodes.OutOfRange));
            }
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        return request.MaxDataLossMinutes is null && request.MaxDowntimeMinutes is null
            ? null
            : new RecoveryObjective { MaxDataLossMinutes = request.MaxDataLossMinutes, MaxDowntimeMinutes = request.MaxDowntimeMinutes };
    }

    public static string KindMeaning(BackupKind kind) => ApiText.Get(kind switch
    {
        BackupKind.Differential => JobCodes.KindMeaningDifferential,
        BackupKind.Log => JobCodes.KindMeaningLog,
        _ => JobCodes.KindMeaningFull,
    });

    public static string Describe(StoredBackupJob stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var builder = new StringBuilder();
        builder.Append(ArtifactNames.KindName(stored.Job.Kind)).Append(' ').Append(JobScheduleText.Canonical(stored.Job.Schedule));
        return builder.ToString();
    }
}
