using System.Globalization;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Engines.PostgreSql.Physical;

namespace Laganor.Engines.PostgreSql;

public sealed class PostgreSqlChain : IEngineChain
{
    private readonly IPostgreSqlBackup _backup;

    public PostgreSqlChain(IPostgreSqlBackup backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        _backup = backup;
    }

    public bool IsDifferentialBase(ChainArtifact full, ChainArtifact differential) => false;

    public LogFit FitLog(ChainArtifact previous, ChainArtifact log) => Fit(previous, log);

    public IReadOnlyCollection<string>? DatabasesIn(ChainArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return IsCluster(artifact) ? PostgreSqlBackupService.DatabasesOf(artifact.Metadata) : null;
    }

    public static bool IsCluster(ChainArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return PostgreSqlBackupService.IsPhysical(artifact.Metadata);
    }

    public static LogFit Fit(ChainArtifact previous, ChainArtifact log)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(log);
        if (!IsCluster(previous) || !IsCluster(log)
            || PostgreSqlBackupService.EndOf(previous) is not { } previousEnd
            || PostgreSqlBackupService.StartOf(log) is not { } start
            || PostgreSqlBackupService.EndOf(log) is not { } end
            || !Same(previous, log, PhysicalNames.SystemId)
            || !Same(previous, log, PhysicalNames.Timeline))
        {
            return LogFit.Gap;
        }

        if (start > previousEnd)
        {
            return LogFit.Gap;
        }

        return end > previousEnd ? LogFit.Continues : LogFit.Before;
    }

    public static ChainCheckResult Choose(IReadOnlyList<ChainCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var logs = candidates.Where(c => c.Artifact.Kind == BackupKind.Log && IsCluster(c.Artifact)).ToList();
        var fulls = candidates
            .Where(c => c.Artifact.Kind == BackupKind.Full && c.Stored && IsCluster(c.Artifact) && PostgreSqlBackupService.EndOf(c.Artifact) is not null)
            .ToList();
        var newestLog = logs.FirstOrDefault();
        if (newestLog is not null)
        {
            if (newestLog.Stored)
            {
                return ChainCheckResult.Continues(newestLog.Artifact.ArtifactId);
            }

            var restart = fulls.FirstOrDefault(f => f.Artifact.StartedUtc > newestLog.Artifact.StartedUtc);
            return restart is null ? ChainCheckResult.Broken(ChainCodes.BaseFailed) : ChainCheckResult.Continues(restart.Artifact.ArtifactId);
        }

        return fulls.FirstOrDefault() is { } full
            ? ChainCheckResult.Continues(full.Artifact.ArtifactId)
            : ChainCheckResult.Broken(ChainCodes.NoBase);
    }

    public static string? CheckServer(ChainArtifact parent, ServerIdentity identity, ReplicationSlotState? slot)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(identity);
        if (parent.Metadata.TryGetValue(PhysicalNames.SystemId, out var system) && !string.Equals(system, identity.SystemId, StringComparison.Ordinal))
        {
            return PostgreSqlErrorCodes.WalServerChanged;
        }

        if (parent.Metadata.TryGetValue(PhysicalNames.Timeline, out var timeline)
            && !string.Equals(timeline, identity.Timeline.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return PostgreSqlErrorCodes.WalTimelineChanged;
        }

        if (slot is null)
        {
            return PostgreSqlErrorCodes.WalSlotMissing;
        }

        return slot.RestartLsn is not { } restart
               || string.Equals(slot.WalStatus, "lost", StringComparison.Ordinal)
               || PostgreSqlBackupService.EndOf(parent) is not { } end
               || restart > end
            ? PostgreSqlErrorCodes.WalLost
            : null;
    }

    public async Task<ChainCheckResult> CheckAsync(ChainCheckRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind != BackupKind.Log)
        {
            throw new EngineOperationException(EngineErrorCodes.CapabilityNotSupported, "PostgreSQL chains only exist for WAL backups of the whole server.");
        }

        var chosen = Choose(request.Candidates);
        if (!chosen.Intact)
        {
            return chosen;
        }

        var parent = request.Candidates.First(c => c.Artifact.ArtifactId == chosen.ParentArtifactId).Artifact;
        var identity = await _backup.IdentifyAsync(request.Server, cancellationToken).ConfigureAwait(false);
        var slot = await _backup.ReadSlotAsync(request.Server, PhysicalNames.SlotFor(request.Server.Id), cancellationToken).ConfigureAwait(false);
        return CheckServer(parent, identity, slot) is { } code ? ChainCheckResult.Broken(code) : chosen;
    }

    public Task RestoreChainAsync(ChainRestoreRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
        => throw new EngineOperationException(
            EngineErrorCodes.CapabilityNotSupported,
            "PostgreSQL restores WAL chains through the engine restore, not the chain restore.");

    private static bool Same(ChainArtifact previous, ChainArtifact log, string key)
        => !previous.Metadata.TryGetValue(key, out var a) || !log.Metadata.TryGetValue(key, out var b) || string.Equals(a, b, StringComparison.Ordinal);
}
