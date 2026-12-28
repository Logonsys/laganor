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

        if (start > previousEnd || !HoldsAllWal(log))
        {
            return LogFit.Gap;
        }

        return end > previousEnd ? LogFit.Continues : LogFit.Before;
    }

    public static bool HoldsAllWal(ChainArtifact log)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (Number(log, PhysicalNames.WalFiles) is { } files
            && Number(log, PhysicalNames.WalSegmentSize) is { } segmentSize and > 0
            && PostgreSqlBackupService.StartOf(log) is { } start
            && PostgreSqlBackupService.EndOf(log) is { } end)
        {
            return files >= WalFolder.SegmentsBetween(start, end, segmentSize);
        }

        return true;
    }

    public static ChainCheckResult Choose(IReadOnlyList<ChainCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var logs = candidates.Where(c => c.Artifact.Kind == BackupKind.Log && IsCluster(c.Artifact)).ToList();
        var fulls = candidates
            .Where(c => c.Artifact.Kind == BackupKind.Full && c.Stored && IsCluster(c.Artifact) && PostgreSqlBackupService.EndOf(c.Artifact) is not null)
            .ToList();
        var newestLog = logs.FirstOrDefault();
        if (logs.FirstOrDefault(l => l.Stored && !HoldsAllWal(l.Artifact)) is { } damaged)
        {
            if (fulls.FirstOrDefault(f => f.Artifact.StartedUtc > damaged.Artifact.StartedUtc) is not { } since)
            {
                return ChainCheckResult.Broken(ChainCodes.LogGap);
            }

            if (damaged == newestLog)
            {
                return ChainCheckResult.Continues(since.Artifact.ArtifactId);
            }
        }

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

    public static string? CheckServer(ChainArtifact parent, ServerIdentity identity, ReplicationSlotState? slot, string? walFolder = null)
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
               || (restart > end && !IsReceived(parent, walFolder, end, restart))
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
        var walFolder = request.Staging is { } staging
            ? WalFolder.For(staging.AgentDirectory, PhysicalNames.SlotFor(request.Server.Id), identity.SystemId, identity.Timeline)
            : null;
        return CheckServer(parent, identity, slot, walFolder) is { } code ? ChainCheckResult.Broken(code) : chosen;
    }

    private static bool IsReceived(ChainArtifact parent, string? walFolder, Lsn end, Lsn restart)
        => walFolder is not null
           && Number(parent, PhysicalNames.WalSegmentSize) is { } segmentSize
           && WalFolder.Covers(walFolder, end, restart, segmentSize);

    public Task RestoreChainAsync(ChainRestoreRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
        => throw new EngineOperationException(
            EngineErrorCodes.CapabilityNotSupported,
            "PostgreSQL restores WAL chains through the engine restore, not the chain restore.");

    private static long? Number(ChainArtifact artifact, string key)
        => artifact.Metadata.TryGetValue(key, out var text) && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static bool Same(ChainArtifact previous, ChainArtifact log, string key)
        => !previous.Metadata.TryGetValue(key, out var a) || !log.Metadata.TryGetValue(key, out var b) || string.Equals(a, b, StringComparison.Ordinal);
}
