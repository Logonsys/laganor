using System.Text;
using Laganor.Core.Catalog;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Persistence.Json;
using Laganor.Persistence.Storage;

namespace Laganor.Persistence.Jobs;

internal static class BackupJobMapping
{
    public static string NormalizeName(string name)
        => name.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant();

    public static void CopyTo(string sourceId, BackupJob job, BackupJobEntity entity)
    {
        entity.SourceId = sourceId;
        entity.Id = job.Id;
        entity.Name = job.Name.Trim();
        entity.NormalizedName = NormalizeName(job.DisplayName);
        entity.Kind = ArtifactNames.KindName(job.Kind);
        entity.Unit = ArtifactNames.UnitKindOf(job.Unit);
        entity.Enabled = job.Enabled;
        entity.Schedule = PersistenceJson.Serialize(job.Schedule);
        entity.Scope = PersistenceJson.Serialize(job.Scope);
        entity.Parallelism = job.Parallelism;
        entity.Rules = PersistenceJson.Serialize(job.Rules);
        entity.Retry = PersistenceJson.Serialize(job.Retry);
        entity.StopAfterSeconds = job.StopAfter is { } stop ? (long)stop.TotalSeconds : null;
        entity.AlertAfterSeconds = job.AlertAfter is { } alert ? (long)alert.TotalSeconds : null;
        entity.Targets = PersistenceJson.Serialize(job.Targets);
    }

    public static BackupJob ToJob(BackupJobEntity entity) => new()
    {
        Id = entity.Id,
        Name = entity.Name,
        Kind = ArtifactNames.KindOf(entity.Kind),
        Unit = ArtifactNames.UnitOf(entity.Unit),
        Enabled = entity.Enabled,
        Schedule = PersistenceJson.Deserialize<JobSchedule>(entity.Schedule),
        Scope = PersistenceJson.Deserialize<JobScope>(entity.Scope),
        Parallelism = entity.Parallelism,
        Rules = PersistenceJson.Deserialize<JobRules>(entity.Rules),
        Retry = PersistenceJson.Deserialize<JobRetry>(entity.Retry),
        StopAfter = entity.StopAfterSeconds is { } stop ? TimeSpan.FromSeconds(stop) : null,
        AlertAfter = entity.AlertAfterSeconds is { } alert ? TimeSpan.FromSeconds(alert) : null,
        Targets = PersistenceJson.Deserialize<List<JobTarget>>(entity.Targets),
    };

    public static StoredBackupJob ToStored(BackupJobEntity entity)
        => new(entity.SourceId, ToJob(entity), entity.Version, entity.CreatedUtc, entity.UpdatedUtc);

    public static IReadOnlyList<BackupJob> Ordered(IEnumerable<BackupJobEntity> entities)
        => [.. entities.OrderBy(e => e.CreatedUtc).ThenBy(e => e.Id, StringComparer.Ordinal).Select(ToJob)];

    public static bool IsJobKind(BackupKind kind) => BackupJob.IsJobKind(kind);
}
