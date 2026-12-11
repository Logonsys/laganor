using System.Collections.Concurrent;
using System.Globalization;
using Laganor.Core.Chains;
using Laganor.Core.Engines;

namespace Laganor.Core.Tests.Fakes;

internal sealed class FakeChain : IEngineChain
{
    public const string EngineId = "fake-chain";
    public const string FirstKey = EngineId + ".first";
    public const string LastKey = EngineId + ".last";
    public const string SetKey = EngineId + ".set";
    public const string BaseKey = EngineId + ".base";
    public const string SimpleCode = EngineId + ".simple-recovery";
    public const string ResetCode = EngineId + ".log-chain-reset";

    private readonly Dictionary<string, DatabaseState> _databases = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public ConcurrentQueue<ChainRestoreRequest> Restores { get; } = new();

    public ConcurrentQueue<ChainCheckRequest> Checks { get; } = new();

    public Exception? CheckFailure { get; set; }

    public static ChainArtifact Artifact(string id, BackupKind kind, DateTimeOffset started, long first, long last, string? set = null, string? baseSet = null, bool copyOnly = false)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [FirstKey] = first.ToString(CultureInfo.InvariantCulture),
            [LastKey] = last.ToString(CultureInfo.InvariantCulture),
        };
        if (set is not null)
        {
            metadata[SetKey] = set;
        }

        if (baseSet is not null)
        {
            metadata[BaseKey] = baseSet;
        }

        return new ChainArtifact(id, kind, copyOnly, started, started.AddMinutes(1), metadata);
    }

    public IReadOnlyDictionary<string, string> Record(BackupRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Take(request.Database, request.Method.Kind, request.CopyOnly ?? false);
    }

    public void TakeOutsideFull(string database) => Take(database, BackupKind.Full, copyOnly: false);

    public void TakeOutsideLog(string database) => Take(database, BackupKind.Log, copyOnly: false);

    public void SwitchToSimple(string database)
    {
        lock (_gate)
        {
            var state = StateOf(database);
            state.Simple = true;
            state.LastLog = null;
        }
    }

    public void SwitchToFull(string database)
    {
        lock (_gate)
        {
            StateOf(database).Simple = false;
        }
    }

    public bool IsDifferentialBase(ChainArtifact full, ChainArtifact differential)
        => full.Kind == BackupKind.Full
           && differential.Kind == BackupKind.Differential
           && full.Metadata.TryGetValue(SetKey, out var set)
           && differential.Metadata.TryGetValue(BaseKey, out var baseSet)
           && string.Equals(set, baseSet, StringComparison.Ordinal);

    public LogFit FitLog(ChainArtifact previous, ChainArtifact log)
    {
        if (Number(log, FirstKey) is not { } first || Number(log, LastKey) is not { } last || Number(previous, LastKey) is not { } previousLast)
        {
            return LogFit.Gap;
        }

        if (previous.Kind == BackupKind.Log)
        {
            return first == previousLast ? LogFit.Continues : first > previousLast ? LogFit.Gap : LogFit.Before;
        }

        if (last <= previousLast)
        {
            return LogFit.Before;
        }

        return first <= previousLast ? LogFit.Continues : LogFit.Gap;
    }

    public Task<ChainCheckResult> CheckAsync(ChainCheckRequest request, CancellationToken cancellationToken = default)
    {
        Checks.Enqueue(request);
        if (CheckFailure is not null)
        {
            return Task.FromException<ChainCheckResult>(CheckFailure);
        }

        DatabaseState state;
        lock (_gate)
        {
            state = StateOf(request.Database).Copy();
        }

        var fulls = request.Candidates.Where(c => c.Artifact.Kind == BackupKind.Full).ToList();
        if (request.Kind == BackupKind.Differential)
        {
            if (state.DifferentialBase is not { } baseSet)
            {
                return Task.FromResult(ChainCheckResult.Broken(ChainCodes.NoBase));
            }

            var match = fulls.FirstOrDefault(f => f.Artifact.Metadata.TryGetValue(SetKey, out var set) && set == baseSet);
            return Task.FromResult(match is null
                ? ChainCheckResult.Broken(fulls.Count == 0 ? ChainCodes.NoBase : ChainCodes.ForeignBackup)
                : match.Stored ? ChainCheckResult.Continues(match.Artifact.ArtifactId) : ChainCheckResult.Broken(ChainCodes.BaseFailed));
        }

        if (state.Simple)
        {
            return Task.FromResult(ChainCheckResult.Broken(SimpleCode));
        }

        var logs = request.Candidates.Where(c => c.Artifact.Kind == BackupKind.Log).ToList();
        if (state.LastLog is not { } next)
        {
            return Task.FromResult(ChainCheckResult.Broken(logs.Count > 0 ? ResetCode : ChainCodes.NoBase));
        }

        var previous = logs.FirstOrDefault();
        var restarting = fulls.FirstOrDefault(f => f.Stored
                                                   && (previous is null || f.Artifact.StartedUtc > previous.Artifact.StartedUtc)
                                                   && Number(f.Artifact, LastKey) >= next);
        if (previous is not null && Number(previous.Artifact, LastKey) == next)
        {
            return Task.FromResult(restarting is not null
                ? ChainCheckResult.Continues(restarting.Artifact.ArtifactId)
                : previous.Stored ? ChainCheckResult.Continues(previous.Artifact.ArtifactId) : ChainCheckResult.Broken(ChainCodes.BaseFailed));
        }

        if (restarting is not null)
        {
            return Task.FromResult(ChainCheckResult.Continues(restarting.Artifact.ArtifactId));
        }

        return Task.FromResult(ChainCheckResult.Broken(fulls.Count == 0 && logs.Count == 0 ? ChainCodes.NoBase : ChainCodes.ForeignBackup));
    }

    public Task RestoreChainAsync(ChainRestoreRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
    {
        Restores.Enqueue(request);
        percent?.Report(100);
        return Task.CompletedTask;
    }

    private Dictionary<string, string> Take(string database, BackupKind kind, bool copyOnly)
    {
        lock (_gate)
        {
            var state = StateOf(database);
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            switch (kind)
            {
                case BackupKind.Full:
                    var set = Guid.NewGuid().ToString("N");
                    metadata[SetKey] = set;
                    metadata[FirstKey] = Text(state.Lsn);
                    metadata[LastKey] = Text(state.Lsn + 10);
                    if (!copyOnly)
                    {
                        state.DifferentialBase = set;
                    }

                    if (!state.Simple)
                    {
                        state.LastLog ??= state.Lsn;
                    }

                    state.Lsn += 20;
                    break;
                case BackupKind.Differential:
                    if (state.DifferentialBase is null)
                    {
                        throw new InvalidOperationException("no differential base");
                    }

                    metadata[BaseKey] = state.DifferentialBase;
                    metadata[FirstKey] = Text(state.Lsn);
                    metadata[LastKey] = Text(state.Lsn + 5);
                    state.Lsn += 10;
                    break;
                default:
                    if (state.LastLog is not { } first || state.Simple)
                    {
                        throw new InvalidOperationException("no log chain");
                    }

                    metadata[FirstKey] = Text(first);
                    metadata[LastKey] = Text(state.Lsn);
                    state.LastLog = state.Lsn;
                    state.Lsn += 10;
                    break;
            }

            return metadata;
        }
    }

    private DatabaseState StateOf(string database)
    {
        if (!_databases.TryGetValue(database, out var state))
        {
            state = new DatabaseState();
            _databases[database] = state;
        }

        return state;
    }

    private static long? Number(ChainArtifact artifact, string key)
        => artifact.Metadata.TryGetValue(key, out var text) && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private sealed class DatabaseState
    {
        public long Lsn { get; set; } = 100;

        public long? LastLog { get; set; }

        public string? DifferentialBase { get; set; }

        public bool Simple { get; set; }

        public DatabaseState Copy() => (DatabaseState)MemberwiseClone();
    }
}
