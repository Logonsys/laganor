using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Staging;
using Laganor.Engines.PostgreSql.Archive;

namespace Laganor.Engines.PostgreSql;

public sealed record PostgreSqlRestoreOptions
{
    public int Jobs { get; init; } = 1;

    public bool NoOwner { get; init; }

    public bool NoPrivileges { get; init; }

    public bool ExitOnError { get; init; } = true;

    public static PostgreSqlRestoreOptions From(PostgreSqlSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new PostgreSqlRestoreOptions
        {
            Jobs = settings.RestoreJobs,
            NoOwner = settings.RestoreNoOwner,
            NoPrivileges = settings.RestoreNoPrivileges,
            ExitOnError = settings.RestoreExitOnError,
        };
    }
}

public sealed record PostgreSqlRestoreResult(string Database)
{
    public string? Owner { get; init; }

    public string? OriginalOwner { get; init; }

    public int ErrorCount { get; init; }

    public IReadOnlyList<string> Errors { get; init; } = [];

    public ArchiveToc? Archive { get; init; }

    public bool Succeeded => ErrorCount == 0;
}

public sealed record GlobalsRestoreResult
{
    public int ErrorCount { get; init; }

    public int AlreadyExisted { get; init; }

    public IReadOnlyList<string> Errors { get; init; } = [];

    public GlobalsScript? Script { get; init; }
}

public interface IPostgreSqlBackup : IEngineBackup
{
    Task<ServerIdentity> IdentifyAsync(ServerProfile server, CancellationToken cancellationToken);

    Task<ReplicationSlotState?> ReadSlotAsync(ServerProfile server, string slot, CancellationToken cancellationToken);

    Task<PhysicalSettings> ReadPhysicalSettingsAsync(ServerProfile server, CancellationToken cancellationToken);

    Task<PostgreSqlRestoreResult> RestoreDatabaseAsync(
        StagedArtifact artifact,
        string newDatabaseName,
        PostgreSqlRestoreOptions options,
        IProgress<int>? percent = null,
        CancellationToken cancellationToken = default);

    Task<GlobalsRestoreResult> RestoreGlobalsAsync(
        StagedArtifact artifact,
        bool stopOnError = false,
        CancellationToken cancellationToken = default);

    Task<ArchiveToc> ReadArchiveAsync(
        string path,
        IReadOnlyList<string> clientToolsPaths,
        CancellationToken cancellationToken = default);
}
