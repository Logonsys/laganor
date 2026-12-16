using Laganor.Core.Chains;
using Laganor.Core.Engines;

namespace Laganor.Engines.MySql;

public sealed class MySqlChain : IEngineChain
{
    private readonly EngineFlavor _flavor;
    private readonly MySqlCatalog _catalog;

    public MySqlChain(EngineFlavor flavor, MySqlCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(catalog);
        _flavor = flavor;
        _catalog = catalog;
    }

    public bool IsDifferentialBase(ChainArtifact full, ChainArtifact differential) => false;

    public LogFit FitLog(ChainArtifact previous, ChainArtifact log)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(log);
        return Fit(previous, log, _flavor);
    }

    public static LogFit Fit(ChainArtifact previous, ChainArtifact log, EngineFlavor flavor)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(flavor);
        if (MySqlBackupService.EndOf(previous, flavor) is not { } previousEnd
            || MySqlBackupService.StartOf(log, flavor) is not { } start
            || MySqlBackupService.EndOf(log, flavor) is not { } end)
        {
            return LogFit.Gap;
        }

        if (start == previousEnd)
        {
            return LogFit.Continues;
        }

        if (start > previousEnd)
        {
            return LogFit.Gap;
        }

        return previous.Kind == BackupKind.Full && end > previousEnd ? LogFit.Continues : LogFit.Before;
    }

    public static ChainCheckResult Choose(IReadOnlyList<ChainCandidate> candidates, EngineFlavor flavor)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(flavor);
        var logs = candidates.Where(c => c.Artifact.Kind == BackupKind.Log).ToList();
        var exactFulls = candidates
            .Where(c => c.Artifact.Kind == BackupKind.Full && c.Stored && MySqlBackupService.EndOf(c.Artifact, flavor) is not null)
            .ToList();
        var newestLog = logs.FirstOrDefault();
        if (newestLog is not null)
        {
            if (newestLog.Stored)
            {
                return ChainCheckResult.Continues(newestLog.Artifact.ArtifactId);
            }

            var restart = exactFulls.FirstOrDefault(f => f.Artifact.StartedUtc > newestLog.Artifact.StartedUtc);
            return restart is null ? ChainCheckResult.Broken(ChainCodes.BaseFailed) : ChainCheckResult.Continues(restart.Artifact.ArtifactId);
        }

        if (exactFulls.FirstOrDefault() is { } full)
        {
            return ChainCheckResult.Continues(full.Artifact.ArtifactId);
        }

        return candidates.Any(c => c.Artifact.Kind == BackupKind.Full && c.Stored)
            ? ChainCheckResult.Broken(flavor.Code(MySqlErrorNames.BinaryLogPositionNotExact))
            : ChainCheckResult.Broken(ChainCodes.NoBase);
    }

    public async Task<ChainCheckResult> CheckAsync(ChainCheckRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind != BackupKind.Log)
        {
            throw new EngineOperationException(EngineErrorCodes.CapabilityNotSupported, $"{_flavor.ProductName} chains only exist for binary log backups.");
        }

        var chosen = Choose(request.Candidates, _flavor);
        if (!chosen.Intact)
        {
            return chosen;
        }

        var parent = request.Candidates.First(c => c.Artifact.ArtifactId == chosen.ParentArtifactId).Artifact;
        var start = MySqlBackupService.EndOf(parent, _flavor)!;
        var connection = await _catalog.Connections.OpenAsync(request.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var facts = await MySqlCatalog.ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
            if (!facts.BinaryLogEnabled)
            {
                return ChainCheckResult.Broken(_flavor.Code(MySqlErrorNames.BinaryLogOff));
            }

            if (!string.Equals(facts.BinaryLogFormat, "ROW", StringComparison.OrdinalIgnoreCase))
            {
                return ChainCheckResult.Broken(_flavor.Code(MySqlErrorNames.BinaryLogFormat));
            }

            IReadOnlyList<ServerBinaryLog> logs;
            try
            {
                logs = await MySqlBackupService.ListBinaryLogsAsync(connection, cancellationToken).ConfigureAwait(false);
            }
            catch (MySqlConnector.MySqlException ex) when (ex.Number is 1227 or 1044 or 1045)
            {
                return ChainCheckResult.Broken(_flavor.Code(MySqlErrorNames.BinaryLogPrivilege));
            }
            catch (InvalidDataException)
            {
                return ChainCheckResult.Broken(_flavor.Code(MySqlErrorNames.BinaryLogReadFailed));
            }

            var present = logs.FirstOrDefault(l => string.Equals(l.Name, start.File, StringComparison.Ordinal));
            return present is null || start.Position > present.Size
                ? ChainCheckResult.Broken(_flavor.Code(MySqlErrorNames.BinaryLogPurged))
                : chosen;
        }
    }

    public Task RestoreChainAsync(ChainRestoreRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
        => throw new EngineOperationException(
            EngineErrorCodes.CapabilityNotSupported,
            $"{_flavor.ProductName} restores binary log chains through the engine restore, not the chain restore.");
}
