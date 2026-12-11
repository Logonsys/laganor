using Laganor.Core.Jobs;
using Laganor.Core.Storage;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;

namespace Laganor.Persistence.Jobs;

public static class BackupJobValidator
{
    public static readonly TimeSpan MinStopAfter = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MinAlertAfter = TimeSpan.FromMinutes(1);

    public static IReadOnlyList<ValidationError> Validate(BackupJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var errors = new List<ValidationError>();
        if (!BackupJob.IsValidId(job.Id))
        {
            errors.Add(new ValidationError("id", ValidationCodes.InvalidFormat));
        }

        if (string.IsNullOrWhiteSpace(job.Name))
        {
            errors.Add(new ValidationError("name", ValidationCodes.Required));
        }
        else
        {
            Validation.MaxLength(errors, "name", job.Name.Trim(), BackupJob.MaxNameLength);
        }

        if (!BackupJob.IsJobKind(job.Kind))
        {
            errors.Add(new ValidationError("kind", ValidationCodes.InvalidFormat));
        }

        if (!BackupJob.IsJobUnit(job.Unit))
        {
            errors.Add(new ValidationError("unit", ValidationCodes.InvalidFormat));
        }

        if (job.Schedule is null)
        {
            errors.Add(new ValidationError("schedule", ValidationCodes.Required));
        }
        else
        {
            errors.AddRange(job.Schedule.Validate().Select(field => new ValidationError("schedule." + field, ValidationCodes.InvalidFormat)));
        }

        ValidateScope(job.Scope, errors);
        Validation.Range(errors, "parallelism", job.Parallelism, 1, BackupJob.MaxParallelism);
        if (job.Rules is null)
        {
            errors.Add(new ValidationError("rules", ValidationCodes.Required));
        }

        if (job.Retry is null)
        {
            errors.Add(new ValidationError("retry", ValidationCodes.Required));
        }
        else
        {
            Validation.Range(errors, "retry.attempts", job.Retry.Attempts, 0, JobRetry.MaxAttempts);
            if (job.Retry.Delay < TimeSpan.Zero || job.Retry.Delay > JobRetry.MaxDelay)
            {
                errors.Add(new ValidationError("retry.delay", ValidationCodes.OutOfRange));
            }
        }

        if (job.StopAfter is { } stop && (stop < MinStopAfter || stop > BackupJob.MaxStopAfter))
        {
            errors.Add(new ValidationError("stopAfter", ValidationCodes.OutOfRange));
        }

        if (job.AlertAfter is { } alert && (alert < MinAlertAfter || alert > BackupJob.MaxAlertAfter))
        {
            errors.Add(new ValidationError("alertAfter", ValidationCodes.OutOfRange));
        }

        ValidateTargets(job.Targets, errors);
        return errors;
    }

    private static void ValidateScope(JobScope? scope, List<ValidationError> errors)
    {
        if (scope is null)
        {
            errors.Add(new ValidationError("scope", ValidationCodes.Required));
            return;
        }

        if (!Enum.IsDefined(scope.Mode))
        {
            errors.Add(new ValidationError("scope.mode", ValidationCodes.InvalidFormat));
        }

        if (scope.Databases is null || scope.Databases.Count > JobScope.MaxDatabases)
        {
            errors.Add(new ValidationError("scope.databases", ValidationCodes.TooMany));
            return;
        }

        if (scope.Databases.Any(d => string.IsNullOrWhiteSpace(d) || d.Length > ServerProfileLimits.MaxDatabaseNameLength))
        {
            errors.Add(new ValidationError("scope.databases", ValidationCodes.InvalidFormat));
        }

        if (scope.Databases.Distinct(StringComparer.OrdinalIgnoreCase).Count() != scope.Databases.Count)
        {
            errors.Add(new ValidationError("scope.databases", ValidationCodes.Duplicate));
        }

        if (scope.Mode == JobScopeMode.Chosen && scope.Databases.Count == 0)
        {
            errors.Add(new ValidationError("scope.databases", ValidationCodes.Required));
        }
    }

    private static void ValidateTargets(List<JobTarget>? targets, List<ValidationError> errors)
    {
        if (targets is null)
        {
            errors.Add(new ValidationError("targets", ValidationCodes.Required));
            return;
        }

        if (targets.Count > BackupJob.MaxTargets)
        {
            errors.Add(new ValidationError("targets", ValidationCodes.TooMany));
        }

        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            if (target is null || !StorageTarget.IsValidId(target.TargetId))
            {
                errors.Add(new ValidationError($"targets[{i}].targetId", ValidationCodes.InvalidFormat));
                continue;
            }

            if (target.Retention is { IsValid: false })
            {
                errors.Add(new ValidationError($"targets[{i}].retention", ValidationCodes.InvalidFormat));
            }
        }

        if (targets.Where(t => t is not null).Select(t => t.TargetId).Distinct(StringComparer.Ordinal).Count() != targets.Count(t => t is not null))
        {
            errors.Add(new ValidationError("targets", ValidationCodes.Duplicate));
        }
    }
}
