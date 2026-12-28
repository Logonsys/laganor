using System.Collections.Concurrent;
using Laganor.Core.Auditing;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Laganor.Core.Retention;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Microsoft.Extensions.Logging.Abstractions;

namespace Laganor.Core.Tests.Fakes;

internal sealed class InMemoryBackupCatalog : IBackupCatalog
{
    private readonly ConcurrentDictionary<string, CatalogArtifact> _artifacts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Artifact, string Target), CatalogCopy> _copies = new();

    public IReadOnlyList<CatalogArtifact> Artifacts => [.. _artifacts.Values.OrderBy(a => a.ArtifactId, StringComparer.Ordinal)];

    public IReadOnlyList<CatalogCopy> Copies
        => [.. _copies.Values.OrderBy(c => c.ArtifactId, StringComparer.Ordinal).ThenBy(c => c.TargetId, StringComparer.Ordinal)];

    public List<CatalogCopy> CopyHistory { get; } = [];

    public void Clear()
    {
        _artifacts.Clear();
        _copies.Clear();
    }

    public Task UpsertArtifactAsync(CatalogArtifact artifact, CancellationToken cancellationToken = default)
    {
        _artifacts[artifact.ArtifactId] = artifact;
        return Task.CompletedTask;
    }

    public Task UpsertCopyAsync(CatalogCopy copy, CancellationToken cancellationToken = default)
    {
        if (!_artifacts.ContainsKey(copy.ArtifactId))
        {
            throw new InvalidOperationException($"Artifact {copy.ArtifactId} is not in the catalog.");
        }

        _copies[(copy.ArtifactId, copy.TargetId)] = copy;
        lock (CopyHistory)
        {
            CopyHistory.Add(copy);
        }

        return Task.CompletedTask;
    }

    public Task<CatalogArtifact?> GetArtifactAsync(string artifactId, CancellationToken cancellationToken = default)
        => Task.FromResult(_artifacts.TryGetValue(artifactId, out var artifact) ? artifact : null);

    public Task<IReadOnlyList<CatalogCopy>> GetCopiesAsync(string artifactId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<CatalogCopy>>(
            [.. _copies.Values.Where(c => c.ArtifactId == artifactId).OrderBy(c => c.TargetId, StringComparer.Ordinal)]);

    public Task<IReadOnlyList<CatalogEntry>> ListAsync(CatalogQuery query, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<CatalogEntry> entries =
        [
            .. _copies.Values
                .Where(c => query.TargetId is null || c.TargetId == query.TargetId)
                .Where(c => query.States is not { Count: > 0 } || query.States.Contains(c.State))
                .Select(c => new CatalogEntry(_artifacts[c.ArtifactId], c))
                .Where(e => query.SourceId is null || e.Artifact.SourceId == query.SourceId)
                .Where(e => query.Unit is null || e.Artifact.Unit == query.Unit)
                .Where(e => query.UnitKind is null || e.Artifact.UnitKind == query.UnitKind)
                .OrderBy(e => e.Artifact.StartedUtc)
                .ThenBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
                .ThenBy(e => e.Copy.TargetId, StringComparer.Ordinal),
        ];
        return Task.FromResult(entries);
    }

    public CatalogCopy Copy(string artifactId, string targetId) => _copies[(artifactId, targetId)];
}

internal sealed class InMemoryTargetStore : IStorageTargetStore
{
    public List<StorageTarget> Targets { get; } = [];

    public Exception? Failure { get; set; }

    public Task<IReadOnlyList<StorageTarget>> ListAsync(CancellationToken cancellationToken = default)
        => Failure is not null
            ? Task.FromException<IReadOnlyList<StorageTarget>>(Failure)
            : Task.FromResult<IReadOnlyList<StorageTarget>>([.. Targets.Select(t => t.Clone())]);

    public Task<StorageTarget?> GetAsync(string id, CancellationToken cancellationToken = default)
        => Task.FromResult(Targets.FirstOrDefault(t => t.Id == id)?.Clone());
}

internal sealed class RecordingAuditRecorder : IAuditRecorder
{
    private readonly List<AuditEvent> _events = [];

    public IReadOnlyList<AuditEvent> Events
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    public Task RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        lock (_events)
        {
            _events.Add(auditEvent);
        }

        return Task.CompletedTask;
    }
}

internal sealed class StorageHarness : IDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 3, 29, 1, 30, 0, TimeSpan.Zero);

    public StorageHarness(FakeEngine? engine = null)
    {
        Engine = engine ?? FakeEngine.ServerWrites();
        Time = new TestTimeProvider(Start);
        StagingDirectory = Path.Combine(Temp.Path, "staging");
        Paths = new AppPaths(Path.Combine(Temp.Path, "data"));
        Server = new ServerProfile { Id = "erp", Name = "ERP", Engine = Engine.Id, StagingDirectory = StagingDirectory };
        Options.Servers.Add(Server);
        Options.Encryption.ChunkSize = BackupCipher.MinChunkSize;
        Options.Backup.Compression = false;
        Keyring = new Keyring(Secrets, Time);
        Keyring.CreateFirstKey();
        Encryptor = new BackupEncryptor(Keyring, new StaticOptionsMonitor<LaganorOptions>(Options));
        Memory = new InMemoryStorageProvider(Time);
        Providers = new StorageProviderRegistry([Memory], Secrets);
    }

    public TempDirectory Temp { get; } = new();

    public TestTimeProvider Time { get; }

    public LaganorOptions Options { get; } = new();

    public FakeEngine Engine { get; }

    public ServerProfile Server { get; }

    public string StagingDirectory { get; }

    public AppPaths Paths { get; }

    public InMemorySecretStore Secrets { get; } = new();

    public Keyring Keyring { get; }

    public IBackupEncryptor Encryptor { get; }

    public InMemoryStorageProvider Memory { get; }

    public StorageProviderRegistry Providers { get; }

    public InMemoryTargetStore Targets { get; } = new();

    public InMemoryBackupCatalog Catalog { get; } = new();

    public RecordingAuditRecorder Audit { get; } = new();

    public FakeRetentionService Retention { get; } = new();

    public FakeNotifier Notifier { get; } = new();

    public InMemoryRunHistory History { get; } = new();

    public StorageTarget AddTarget(string id, bool enabled = true)
    {
        var target = InMemoryStorageProvider.Target(id, enabled: enabled);
        Targets.Targets.Add(target);
        return target;
    }

    public InMemoryObjectStore Bucket(string targetId) => Memory.Bucket(targetId);

    public StorageFaults Faults(string targetId) => Memory.Faults(targetId);

    public BackupOrchestrator CreateOrchestrator(
        IRunLock? runLock = null,
        IRetentionService? retention = null,
        IDatabaseEngineRegistry? engines = null,
        IBackupEncryptor? encryptor = null)
        => new(
            new StaticOptionsMonitor<LaganorOptions>(Options),
            engines ?? new DatabaseEngineRegistry([Engine]),
            encryptor ?? Encryptor,
            Targets,
            Providers,
            Catalog,
            retention ?? Retention,
            Notifier,
            History,
            runLock ?? new FileRunLock(Paths),
            Audit,
            new UploadThrottles(new StaticOptionsMonitor<LaganorOptions>(Options), Time),
            Paths,
            Time,
            NullLogger<BackupOrchestrator>.Instance)
        {
            Jitter = () => 0,
        };

    public RestoreService CreateRestore(IDatabaseEngineRegistry? engines = null, IBackupEncryptor? encryptor = null)
        => new(
            new StaticOptionsMonitor<LaganorOptions>(Options),
            Catalog,
            Targets,
            Providers,
            encryptor ?? Encryptor,
            engines ?? new DatabaseEngineRegistry([Engine]),
            Paths,
            Time,
            NullLogger<RestoreService>.Instance)
        {
            Jitter = () => 0,
        };

    public RetentionService CreateRetention(IDatabaseEngineRegistry? engines = null)
        => new(
            new StaticOptionsMonitor<LaganorOptions>(Options),
            Catalog,
            Targets,
            Providers,
            Audit,
            engines ?? new DatabaseEngineRegistry([Engine]),
            Paths,
            Time,
            NullLogger<RetentionService>.Instance);

    public CatalogMaintenance CreateMaintenance(IBackupEncryptor? encryptor = null)
        => new(
            Catalog,
            Targets,
            Providers,
            encryptor ?? Encryptor,
            Audit,
            new StaticOptionsMonitor<LaganorOptions>(Options),
            Paths,
            Time,
            NullLogger<CatalogMaintenance>.Instance);

    public async Task<BackupRunReport> BackUpAsync(CancellationToken cancellationToken)
        => await CreateOrchestrator().RunAsync(Server, cancellationToken: cancellationToken);

    public void Dispose() => Temp.Dispose();
}
