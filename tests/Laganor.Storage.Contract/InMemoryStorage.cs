using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Laganor.Core.Storage;

namespace Laganor.Storage.Contract;

public enum StorageOperation
{
    Put,
    OpenRead,
    Stat,
    List,
    Delete,
    Probe,
}

public sealed record StoredBlob(byte[] Data, DateTimeOffset LastModifiedUtc, DateTimeOffset? RetainUntilUtc);

public sealed class InMemoryObjectStore
{
    private readonly ConcurrentDictionary<string, StoredBlob> _objects = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> Keys => [.. _objects.Keys.Order(StringComparer.Ordinal)];

    public int Count => _objects.Count;

    public bool Contains(string key) => _objects.ContainsKey(key);

    public byte[] Get(string key) => _objects[key].Data;

    public StoredBlob? Find(string key) => _objects.TryGetValue(key, out var blob) ? blob : null;

    public void Set(string key, byte[] data, DateTimeOffset modified, DateTimeOffset? retainUntil = null)
        => _objects[key] = new StoredBlob([.. data], modified, retainUntil);

    public void Corrupt(string key, int offset = 0)
    {
        var blob = _objects[key];
        var data = blob.Data.ToArray();
        data[Math.Min(offset, data.Length - 1)] ^= 0x5A;
        _objects[key] = blob with { Data = data };
    }

    public void Touch(string key, DateTimeOffset modified) => _objects[key] = _objects[key] with { LastModifiedUtc = modified };

    public void Lock(string key, DateTimeOffset retainUntil) => _objects[key] = _objects[key] with { RetainUntilUtc = retainUntil };

    public bool Remove(string key) => _objects.TryRemove(key, out _);

    internal IEnumerable<KeyValuePair<string, StoredBlob>> Snapshot() => [.. _objects];
}

public sealed class StorageFaults
{
    private readonly ConcurrentDictionary<StorageOperation, ConcurrentQueue<Func<string, Exception?>>> _queued = new();
    private readonly ConcurrentDictionary<StorageOperation, Func<string, Exception?>> _always = new();
    private int _putCalls;

    public int PutCalls => Volatile.Read(ref _putCalls);

    public Func<string, CancellationToken, Task>? BeforePut { get; set; }

    public Func<string, long, CancellationToken, Task>? DuringPut { get; set; }

    public long? FailPutAfterBytes { get; set; }

    public Exception? PutFailureAfterBytes { get; set; }

    public Func<StoredObject, StoredObject>? MisreportPut { get; set; }

    public Func<string, byte[], Exception?>? InspectPut { get; set; }

    public Action<string>? OnDelete { get; set; }

    public void FailNext(StorageOperation operation, Exception exception, int times = 1)
    {
        var queue = _queued.GetOrAdd(operation, _ => new ConcurrentQueue<Func<string, Exception?>>());
        for (var i = 0; i < times; i++)
        {
            queue.Enqueue(_ => exception);
        }
    }

    public void FailAlways(StorageOperation operation, Func<string, Exception?> failure) => _always[operation] = failure;

    public void Clear(StorageOperation operation)
    {
        _always.TryRemove(operation, out _);
        _queued.TryRemove(operation, out _);
    }

    public static StorageException Transient(string message = "injected transient failure")
        => new(StorageErrorKind.Transient, StorageErrorCodes.Unavailable, message);

    public static StorageException Permanent(string message = "injected permanent failure")
        => new(StorageErrorKind.Permanent, StorageErrorCodes.AccessDenied, message);

    internal void Throw(StorageOperation operation, string key)
    {
        if (operation == StorageOperation.Put)
        {
            Interlocked.Increment(ref _putCalls);
        }

        if (_queued.TryGetValue(operation, out var queue) && queue.TryDequeue(out var next) && next(key) is { } queued)
        {
            throw queued;
        }

        if (_always.TryGetValue(operation, out var always) && always(key) is { } failure)
        {
            throw failure;
        }
    }
}

public sealed class InMemoryBackupStorage : IBackupStorage
{
    private readonly InMemoryObjectStore _store;
    private readonly StorageFaults _faults;
    private readonly TimeProvider _time;

    public InMemoryBackupStorage(
        InMemoryObjectStore? store = null,
        StorageFaults? faults = null,
        TimeProvider? time = null,
        StorageCapabilities? capabilities = null)
    {
        _store = store ?? new InMemoryObjectStore();
        _faults = faults ?? new StorageFaults();
        _time = time ?? TimeProvider.System;
        Capabilities = capabilities ?? InMemoryStorageProvider.DefaultCapabilities;
    }

    public InMemoryObjectStore Store => _store;

    public StorageFaults Faults => _faults;

    public StorageCapabilities Capabilities { get; }

    public bool Disposed { get; private set; }

    public async Task<StoredObject> PutAsync(
        string key,
        Stream content,
        StoragePutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        StorageKey.Validate(key);
        ArgumentNullException.ThrowIfNull(content);
        _faults.Throw(StorageOperation.Put, key);
        if (_faults.BeforePut is { } before)
        {
            await before(key, cancellationToken);
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        while (true)
        {
            var read = await content.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, read);
            if (_faults.DuringPut is { } during)
            {
                await during(key, buffer.Length, cancellationToken);
            }

            if (_faults.FailPutAfterBytes is { } limit && buffer.Length >= limit)
            {
                throw _faults.PutFailureAfterBytes ?? StorageFaults.Transient("injected failure during upload");
            }

            if (Capabilities.MaxObjectSizeBytes is { } max && buffer.Length > max)
            {
                throw new StorageException(StorageErrorKind.Permanent, StorageErrorCodes.ObjectTooLarge, "The object is too large.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_faults.InspectPut?.Invoke(key, buffer.ToArray()) is { } inspected)
        {
            throw inspected;
        }

        var existing = _store.Find(key);
        if (existing?.RetainUntilUtc is { } locked && locked > _time.GetUtcNow())
        {
            throw new StorageException(
                StorageErrorKind.ImmutableRefused,
                StorageErrorCodes.ObjectImmutable,
                "The object is locked.",
                retainUntilUtc: locked);
        }

        var data = buffer.ToArray();
        var now = _time.GetUtcNow();
        _store.Set(key, data, now, options?.RetainUntilUtc);
        var stored = new StoredObject(key, data.Length, now)
        {
            Checksum = Capabilities.ReportsChecksum ? new ContentHash(ContentHash.Sha256, Convert.ToHexString(SHA256.HashData(data))) : null,
            RetainUntilUtc = options?.RetainUntilUtc,
        };
        return _faults.MisreportPut is { } misreport ? misreport(stored) : stored;
    }

    public Task<Stream> OpenReadAsync(string key, long offset = 0, CancellationToken cancellationToken = default)
    {
        StorageKey.Validate(key);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        cancellationToken.ThrowIfCancellationRequested();
        _faults.Throw(StorageOperation.OpenRead, key);
        var blob = _store.Find(key) ?? throw NotFound(key);
        var start = (int)Math.Min(offset, blob.Data.Length);
        return Task.FromResult<Stream>(new MemoryStream(blob.Data, start, blob.Data.Length - start, writable: false));
    }

    public Task<StoredObject?> StatAsync(string key, CancellationToken cancellationToken = default)
    {
        StorageKey.Validate(key);
        cancellationToken.ThrowIfCancellationRequested();
        _faults.Throw(StorageOperation.Stat, key);
        var blob = _store.Find(key);
        return Task.FromResult(blob is null
            ? null
            : new StoredObject(key, blob.Data.Length, blob.LastModifiedUtc) { RetainUntilUtc = blob.RetainUntilUtc });
    }

    public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        StorageKey.ValidatePrefix(prefix);
        await Task.Yield();
        _faults.Throw(StorageOperation.List, prefix);
        foreach (var (key, blob) in _store.Snapshot().Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new StoredObject(key, blob.Data.Length, blob.LastModifiedUtc) { RetainUntilUtc = blob.RetainUntilUtc };
        }
    }

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        StorageKey.Validate(key);
        cancellationToken.ThrowIfCancellationRequested();
        _faults.Throw(StorageOperation.Delete, key);
        var blob = _store.Find(key);
        if (blob is null)
        {
            return Task.FromResult(false);
        }

        if (blob.RetainUntilUtc is { } locked && locked > _time.GetUtcNow())
        {
            throw new StorageException(
                StorageErrorKind.ImmutableRefused,
                StorageErrorCodes.ObjectImmutable,
                "The object is locked.",
                retainUntilUtc: locked);
        }

        var removed = _store.Remove(key);
        _faults.OnDelete?.Invoke(key);
        return Task.FromResult(removed);
    }

    public Task<StorageProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _faults.Throw(StorageOperation.Probe, "");
        }
        catch (StorageException ex)
        {
            return Task.FromResult(StorageProbeResult.Failed(ex.Code, ex.Message));
        }

        return Task.FromResult(new StorageProbeResult
        {
            Reachable = true,
            CanWrite = true,
            CanRead = true,
            CanDelete = true,
            FreeBytes = long.MaxValue,
        });
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    private static StorageException NotFound(string key)
        => new(StorageErrorKind.NotFound, StorageErrorCodes.NotFound, $"Object '{key}' does not exist.");
}

public sealed class InMemoryStorageProvider : IStorageProvider
{
    public const string ProviderKind = "memory";
    public const string BucketSetting = "bucket";
    public const string RequireSecretSetting = "authenticate";
    public const string AccessSecretName = "access-secret";
    public const string OptionsSetting = "options";

    private readonly ConcurrentDictionary<string, InMemoryObjectStore> _buckets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StorageFaults> _faults = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public InMemoryStorageProvider(TimeProvider? time = null, StorageCapabilities? capabilities = null)
    {
        _time = time ?? TimeProvider.System;
        Capabilities = capabilities ?? DefaultCapabilities;
    }

    public static StorageCapabilities DefaultCapabilities { get; } = new()
    {
        AtomicPublish = true,
        SupportsImmutability = true,
        StronglyConsistentListing = true,
        SupportsRangedReads = true,
        ReportsChecksum = true,
        ChecksumAlgorithm = ContentHash.Sha256,
    };

    public string Kind => ProviderKind;

    public StorageCapabilities Capabilities { get; }

    public IReadOnlyList<string> SecretNames { get; } = [AccessSecretName];

    public int Created { get; private set; }

    public List<InMemoryBackupStorage> Instances { get; } = [];

    public ObjectStoreLocation? ServerWriteLocation { get; set; }

    public ObjectStoreLocation? DescribeForServerWrite(StorageTarget target, IStorageSecretSource secrets) => ServerWriteLocation;

    public static StorageTarget Target(string id, string? bucket = null, bool enabled = true) => new()
    {
        Id = id,
        Name = id,
        Kind = ProviderKind,
        Enabled = enabled,
        Settings = new System.Text.Json.Nodes.JsonObject { [BucketSetting] = bucket ?? id },
        Retry = new StorageRetryOptions { MaxAttempts = 3, InitialDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero },
    };

    public InMemoryObjectStore Bucket(string name) => _buckets.GetOrAdd(name, _ => new InMemoryObjectStore());

    public StorageFaults Faults(string bucket) => _faults.GetOrAdd(bucket, _ => new StorageFaults());

    public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var diagnostics = new List<StorageDiagnostic>();
        foreach (var (name, _) in target.Settings)
        {
            if (name is not (BucketSetting or RequireSecretSetting or OptionsSetting))
            {
                diagnostics.Add(new StorageDiagnostic("memory.unknown-setting", $"settings.{name}"));
            }
        }

        if (string.IsNullOrWhiteSpace(target.GetString(BucketSetting)))
        {
            diagnostics.Add(new StorageDiagnostic("memory.bucket-required", $"settings.{BucketSetting}"));
        }

        return diagnostics;
    }

    public IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secrets);
        if (target.GetBoolean(RequireSecretSetting) == true && secrets.GetBytes(AccessSecretName) is null)
        {
            throw new StorageException(StorageErrorKind.Authentication, StorageErrorCodes.SecretMissing, "The access secret is missing.");
        }

        var bucket = target.GetString(BucketSetting)!;
        var storage = new InMemoryBackupStorage(Bucket(bucket), Faults(bucket), _time, Capabilities);
        lock (Instances)
        {
            Created++;
            Instances.Add(storage);
        }

        return storage;
    }
}
