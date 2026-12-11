using System.Text.Json;
using Laganor.Core.Backup;
using Laganor.Persistence.Json;
using Laganor.Persistence.Storage;

namespace Laganor.Persistence.History;

internal static class RunHistoryMapping
{
    public static string Name<TEnum>(TEnum value)
        where TEnum : struct, Enum
        => StoredNames<TEnum>.ToName[value];

    public static TEnum Parse<TEnum>(string name)
        where TEnum : struct, Enum
        => StoredNames<TEnum>.FromName.TryGetValue(name, out var value)
            ? value
            : throw new PersistenceException($"'{name}' is not a known {typeof(TEnum).Name} value in the run history.");

    public static BackupRunEntity ToEntity(BackupRunReport report, RunOutcome outcome)
        => new()
        {
            ServerId = report.ServerId,
            ServerName = report.ServerName,
            EngineId = report.EngineId,
            Trigger = Name(report.Trigger),
            Outcome = Name(outcome),
            StartedUtc = report.StartedUtc,
            FinishedUtc = report.FinishedUtc,
            Cancelled = report.Cancelled,
            Failure = report.Failure is { } failure ? Name(failure) : null,
            FailureDetail = report.FailureDetail,
            SucceededCount = report.SuccessCount,
            FailedCount = report.FailedCount,
            StartedBy = report.StartedBy is { Length: > AuditLimits.MaxActorLength } name ? name[..AuditLimits.MaxActorLength] : report.StartedBy,
            RetentionError = report.RetentionErrorCode,
            JobId = report.JobId,
            JobName = report.JobName is { Length: > Core.Jobs.BackupJob.MaxNameLength } longName ? longName[..Core.Jobs.BackupJob.MaxNameLength] : report.JobName,
            JobKind = report.JobKind,
            StopReason = report.StopReason,
            Databases = [.. report.Results.Select((result, index) => ToEntity(result, index))],
        };

    public static RunHistoryEntry ToEntry(BackupRunEntity entity)
    {
        var results = entity.Databases.OrderBy(d => d.Ordinal).Select(ToResult).ToList();
        var report = new BackupRunReport(entity.StartedUtc, results)
        {
            ServerId = entity.ServerId,
            ServerName = entity.ServerName,
            EngineId = entity.EngineId,
            FinishedUtc = entity.FinishedUtc,
            Cancelled = entity.Cancelled,
            Trigger = Parse<RunTrigger>(entity.Trigger),
            Failure = entity.Failure is { } failure ? Parse<BackupRunFailure>(failure) : null,
            FailureDetail = entity.FailureDetail,
            StartedBy = entity.StartedBy,
            RetentionErrorCode = entity.RetentionError,
            JobId = entity.JobId,
            JobName = entity.JobName,
            JobKind = entity.JobKind,
            StopReason = entity.StopReason,
        };
        return new RunHistoryEntry(entity.Id, Parse<RunOutcome>(entity.Outcome), report);
    }

    public static long UploadedBytes(BackupRunDatabaseEntity entity)
    {
        if (entity.Copies is not { } copies)
        {
            return 0;
        }

        return PersistenceJson.Deserialize<BackupCopyResult[]>(copies)
            .Where(c => c.Status == BackupCopyStatus.Committed)
            .Sum(c => c.CiphertextSize);
    }

    private static BackupRunDatabaseEntity ToEntity(BackupResult result, int ordinal)
        => new()
        {
            Ordinal = ordinal,
            DatabaseName = result.Database,
            Status = Name(result.Status),
            BackupPath = result.BackupPath,
            EncryptedPath = result.EncryptedPath,
            PlainSha256 = result.PlainSha256,
            StorageObjectId = result.StorageObjectId,
            StorageObjectName = result.StorageObjectName,
            SizeBytes = result.SizeBytes,
            DurationMs = (long)result.Duration.TotalMilliseconds,
            FailedPhase = result.FailedPhase is { } phase ? Name(phase) : null,
            ErrorCode = result.ErrorCode,
            ErrorDetail = result.ErrorDetail,
            ArtifactId = result.ArtifactId,
            Copies = result.Copies.Count == 0 ? null : PersistenceJson.Serialize(result.Copies),
            BackupKind = result.BackupKind,
            Attempts = result.Attempts,
            ChainCode = result.ChainCode,
        };

    private static BackupResult ToResult(BackupRunDatabaseEntity entity)
        => new()
        {
            Database = entity.DatabaseName,
            Status = Parse<BackupStatus>(entity.Status),
            BackupPath = entity.BackupPath,
            EncryptedPath = entity.EncryptedPath,
            PlainSha256 = entity.PlainSha256,
            StorageObjectId = entity.StorageObjectId,
            StorageObjectName = entity.StorageObjectName,
            SizeBytes = entity.SizeBytes,
            Duration = TimeSpan.FromMilliseconds(entity.DurationMs),
            FailedPhase = entity.FailedPhase is { } phase ? Parse<BackupPhase>(phase) : null,
            ErrorCode = entity.ErrorCode,
            ErrorDetail = entity.ErrorDetail,
            ArtifactId = entity.ArtifactId,
            Copies = entity.Copies is { } copies ? PersistenceJson.Deserialize<BackupCopyResult[]>(copies) : [],
            BackupKind = entity.BackupKind,
            Attempts = entity.Attempts,
            ChainCode = entity.ChainCode,
        };

    private static class StoredNames<TEnum>
        where TEnum : struct, Enum
    {
        public static readonly Dictionary<TEnum, string> ToName =
            Enum.GetValues<TEnum>().ToDictionary(v => v, v => JsonNamingPolicy.KebabCaseLower.ConvertName(v.ToString()));

        public static readonly Dictionary<string, TEnum> FromName =
            ToName.ToDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);
    }
}
