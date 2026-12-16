using System.Text;
using Laganor.Core.Configuration;
using Laganor.Persistence.Json;
using Laganor.Persistence.Storage;

namespace Laganor.Persistence.Profiles;

internal static class ServerProfileMapping
{
    public static string NormalizeName(string displayName)
        => displayName.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant();

    public static void CopyTo(ServerProfile profile, ServerProfileEntity entity)
    {
        entity.Id = profile.Id;
        entity.Name = profile.Name.Trim();
        entity.NormalizedName = NormalizeName(profile.DisplayName);
        entity.Enabled = profile.Enabled;
        entity.Engine = profile.Engine;
        entity.ConnectionHost = profile.Connection.Host.Trim();
        entity.ConnectionPort = profile.Connection.Port;
        entity.ConnectionUserName = profile.Connection.UserName;
        entity.ConnectionPasswordSecretName = profile.Connection.PasswordSecretName;
        entity.ConnectionTimeoutSeconds = profile.Connection.ConnectTimeoutSeconds;
        entity.DatabaseSelection = PersistenceJson.Serialize(profile.Databases);
        entity.EngineSettings = PersistenceJson.Serialize(
            new SortedDictionary<string, string>(profile.EngineSettings, StringComparer.OrdinalIgnoreCase));
        entity.StagingDirectory = profile.StagingDirectory;
        entity.ServerStagingDirectory = profile.ServerStagingDirectory;
        entity.StoragePrefix = profile.StoragePrefix;
        entity.StorageTargetIds = PersistenceJson.Serialize(profile.StorageTargets ?? []);
        entity.BackupWindow = profile.Window is null ? null : PersistenceJson.Serialize(profile.Window);
        entity.RestoreDrill = profile.Drill is null ? null : PersistenceJson.Serialize(profile.Drill);
        entity.DirectWrite = profile.DirectWrite is null ? null : PersistenceJson.Serialize(profile.DirectWrite);
        entity.StagingShare = profile.StagingShare is null ? null : PersistenceJson.Serialize(profile.StagingShare);
        entity.ObjectiveMaxDataLossMinutes = profile.Objective?.MaxDataLossMinutes;
        entity.ObjectiveMaxDowntimeMinutes = profile.Objective?.MaxDowntimeMinutes;
        entity.PausedUntilUtc = profile.PausedUntilUtc is { } paused ? UtcMillisecondsConverter.Truncate(paused) : null;
    }

    public static ServerProfile ToProfile(ServerProfileEntity entity, IEnumerable<BackupJobEntity> jobs)
    {
        var profile = ToProfile(entity);
        profile.Jobs = [.. Jobs.BackupJobMapping.Ordered(jobs)];
        return profile;
    }

    public static ServerProfile ToProfile(ServerProfileEntity entity)
        => new()
        {
            Id = entity.Id,
            Name = entity.Name,
            Enabled = entity.Enabled,
            Engine = entity.Engine,
            Connection = new ConnectionOptions
            {
                Host = entity.ConnectionHost,
                Port = entity.ConnectionPort,
                UserName = entity.ConnectionUserName,
                PasswordSecretName = entity.ConnectionPasswordSecretName,
                ConnectTimeoutSeconds = entity.ConnectionTimeoutSeconds,
            },
            EngineSettings = new Dictionary<string, string>(
                PersistenceJson.Deserialize<Dictionary<string, string>>(entity.EngineSettings),
                StringComparer.OrdinalIgnoreCase),
            Databases = PersistenceJson.Deserialize<DatabaseSelectionOptions>(entity.DatabaseSelection),
            StagingDirectory = entity.StagingDirectory,
            ServerStagingDirectory = entity.ServerStagingDirectory,
            StoragePrefix = entity.StoragePrefix,
            StorageTargets = PersistenceJson.Deserialize<List<string>>(entity.StorageTargetIds),
            Window = entity.BackupWindow is { } window ? PersistenceJson.Deserialize<Core.Jobs.BackupWindow>(window) : null,
            Drill = entity.RestoreDrill is { } drill ? PersistenceJson.Deserialize<Core.Restore.RestoreDrillPlan>(drill) : null,
            DirectWrite = entity.DirectWrite is { } direct ? PersistenceJson.Deserialize<DirectWriteSettings>(direct) : null,
            StagingShare = entity.StagingShare is { } share ? PersistenceJson.Deserialize<StagingShareSettings>(share) : null,
            Objective = entity.ObjectiveMaxDataLossMinutes is null && entity.ObjectiveMaxDowntimeMinutes is null
                ? null
                : new Core.Jobs.RecoveryObjective
                {
                    MaxDataLossMinutes = entity.ObjectiveMaxDataLossMinutes,
                    MaxDowntimeMinutes = entity.ObjectiveMaxDowntimeMinutes,
                },
            PausedUntilUtc = entity.PausedUntilUtc,
        };

    public static StoredServerProfile ToStored(ServerProfileEntity entity)
        => new(ToProfile(entity), entity.Version, entity.CreatedUtc, entity.UpdatedUtc);

    public static StoredServerProfile ToStored(ServerProfileEntity entity, IEnumerable<BackupJobEntity> jobs)
        => new(ToProfile(entity, jobs), entity.Version, entity.CreatedUtc, entity.UpdatedUtc);
}
