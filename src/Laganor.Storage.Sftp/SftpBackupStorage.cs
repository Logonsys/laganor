using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Laganor.Storage.Sftp;

public sealed class SftpBackupStorage : IBackupStorage, IStorageInspector
{
    public const string PartialPrefix = ".laganor-partial-";
    public const string ProbeDirectory = ".laganor-probe";
    public const string InternalPrefix = ".laganor-";
    public const int ProbeSize = 1024 * 1024;

    private static readonly TimeSpan _skewLimit = TimeSpan.FromMinutes(15);

    private readonly SftpSettings _settings;
    private readonly SftpCredentials _credentials;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _connect = new(1, 1);
    private SftpClient? _client;
    private SftpHostKeyMismatchException? _mismatch;
    private int _partialsCleaned;

    internal SftpBackupStorage(SftpSettings settings, SftpCredentials credentials, TimeProvider time)
    {
        _settings = settings;
        _credentials = credentials;
        _time = time;
    }

    public StorageCapabilities Capabilities { get; } = CapabilitiesFor();

    public SftpSettings Settings => _settings;

    public TimeSpan PartialFileAge { get; init; } = TimeSpan.FromHours(1);

    public static StorageCapabilities CapabilitiesFor() => new()
    {
        AtomicPublish = true,
        SupportsImmutability = false,
        MaxObjectSizeBytes = null,
        StronglyConsistentListing = true,
        SupportsRangedReads = true,
        ReportsChecksum = false,
    };

    public async Task<StoredObject> PutAsync(string key, Stream content, StoragePutOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = PathFor(key);
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        return await GuardAsync(async () =>
        {
            await RequireRootAsync(client, cancellationToken).ConfigureAwait(false);
            await CleanupPartialsOnceAsync(client, cancellationToken).ConfigureAwait(false);
            var directory = ParentOf(path);
            await EnsureDirectoryAsync(client, directory, cancellationToken).ConfigureAwait(false);
            var partial = directory + "/" + PartialPrefix + Guid.NewGuid().ToString("N");
            try
            {
                var stream = await client.OpenAsync(partial, FileMode.CreateNew, FileAccess.Write, cancellationToken).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    await content.CopyToAsync(stream, 256 * 1024, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                await PublishAsync(client, partial, path, cancellationToken).ConfigureAwait(false);
                var attributes = await client.GetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
                return new StoredObject(key, attributes.Size, new DateTimeOffset(attributes.LastWriteTimeUtc, TimeSpan.Zero));
            }
            catch
            {
                await TryDeleteAsync(client, partial).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Stream> OpenReadAsync(string key, long offset = 0, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var path = PathFor(key);
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        return await GuardAsync<Stream>(async () =>
        {
            var attributes = await StatPathAsync(client, path, cancellationToken).ConfigureAwait(false);
            if (attributes is null || !attributes.IsRegularFile)
            {
                throw new StorageException(StorageErrorKind.NotFound, StorageErrorCodes.NotFound, $"Object '{key}' does not exist.");
            }

            var stream = await client.OpenAsync(path, FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false);
            if (offset > 0)
            {
                stream.Seek(Math.Min(offset, attributes.Size), SeekOrigin.Begin);
            }

            return new MappedStream(stream, this);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StoredObject?> StatAsync(string key, CancellationToken cancellationToken = default)
    {
        var path = PathFor(key);
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        return await GuardAsync(async () =>
        {
            var attributes = await StatPathAsync(client, path, cancellationToken).ConfigureAwait(false);
            return attributes is { IsRegularFile: true }
                ? new StoredObject(key, attributes.Size, new DateTimeOffset(attributes.LastWriteTimeUtc, TimeSpan.Zero))
                : null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        StorageKey.ValidatePrefix(prefix);
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        var cut = prefix.LastIndexOf(StorageKey.Separator);
        var start = cut < 0 ? _settings.Root : Join(_settings.Root, prefix[..cut]);
        var attributes = await GuardAsync(() => StatPathAsync(client, start, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (attributes is not { IsDirectory: true })
        {
            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(start);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            var entries = await GuardAsync(() => ListDirectoryAsync(client, directory, cancellationToken), cancellationToken).ConfigureAwait(false);
            foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (entry.Name is "." or ".." || entry.IsSymbolicLink || entry.Name.StartsWith(InternalPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                if (entry.IsDirectory)
                {
                    pending.Push(directory + "/" + entry.Name);
                    continue;
                }

                if (!entry.IsRegularFile)
                {
                    continue;
                }

                var key = KeyOf(directory + "/" + entry.Name);
                if (key is null || !key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                yield return new StoredObject(key, entry.Length, new DateTimeOffset(entry.LastWriteTimeUtc, TimeSpan.Zero));
            }
        }
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var path = PathFor(key);
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        return await GuardAsync(async () =>
        {
            var attributes = await StatPathAsync(client, path, cancellationToken).ConfigureAwait(false);
            if (attributes is not { IsRegularFile: true })
            {
                return false;
            }

            await client.DeleteFileAsync(path, cancellationToken).ConfigureAwait(false);
            await RemoveEmptyParentsAsync(client, ParentOf(path), cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StorageProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        SftpClient client;
        try
        {
            client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException ex)
        {
            return StorageProbeResult.Failed(ex.Code, ex.Message, reachable: ex.Kind != StorageErrorKind.Transient);
        }

        var result = new StorageProbeResult { Reachable = true, ProbeBytes = ProbeSize };
        try
        {
            var root = await StatPathAsync(client, _settings.Root, cancellationToken).ConfigureAwait(false);
            if (root is not { IsDirectory: true })
            {
                return result with { ErrorCode = SftpCodes.RootMissing, Detail = "The root folder does not exist on the SFTP server." };
            }

            result = result with { FreeBytes = await FreeBytesAsync(client, cancellationToken).ConfigureAwait(false) };
            var directory = _settings.Root + (_settings.Root.EndsWith('/') ? "" : "/") + ProbeDirectory;
            await EnsureDirectoryAsync(client, directory, cancellationToken).ConfigureAwait(false);
            var path = directory + "/" + Guid.NewGuid().ToString("N");
            var payload = RandomNumberGenerator.GetBytes(ProbeSize);
            var before = _time.GetUtcNow();
            var write = await client.OpenAsync(path, FileMode.CreateNew, FileAccess.Write, cancellationToken).ConfigureAwait(false);
            await using (write.ConfigureAwait(false))
            {
                await write.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            result = result with { CanWrite = true };
            var attributes = await client.GetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
            var after = _time.GetUtcNow();
            var written = new DateTimeOffset(attributes.LastWriteTimeUtc, TimeSpan.Zero);
            var middle = before + ((after - before) / 2);
            result = result with { ClockSkew = middle - written };
            using var copy = new MemoryStream();
            var read = await client.OpenAsync(path, FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false);
            await using (read.ConfigureAwait(false))
            {
                await read.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            }

            result = result with { CanRead = copy.ToArray().AsSpan().SequenceEqual(payload) };
            await client.DeleteFileAsync(path, cancellationToken).ConfigureAwait(false);
            await TryDeleteDirectoryAsync(client, directory).ConfigureAwait(false);
            result = result with { CanDelete = await StatPathAsync(client, path, cancellationToken).ConfigureAwait(false) is null };
            return result.CanRead ? result : result with { ErrorCode = StorageErrorCodes.IntegrityMismatch };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var mapped = Map(ex);
            return result with { ErrorCode = mapped.Code, Detail = mapped.Message };
        }
    }

    public Task<StorageProtectionFacts> ReadProtectionAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(StorageProtectionFacts.NotSupported with { Reachable = true });

    public async Task InspectAsync(StorageInspectionContext context, PreflightReportBuilder report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);
        report.Add(
            StorageCheckKinds.HostKey,
            CheckStatus.Ok,
            StorageFindings.HostKeyPinned,
            new Dictionary<string, string> { [StorageCheckArguments.Fingerprint] = _settings.HostKeyFingerprint ?? "" });
        report.Add(StorageCheckKinds.Protection, CheckStatus.Ok, StorageFindings.ProtectionNotSupported);
        StoragePreflight.AddClock(report, context.Probe.ClockSkew, _skewLimit);
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        var root = await GuardAsync(() => StatPathAsync(client, _settings.Root, cancellationToken), cancellationToken).ConfigureAwait(false);
        var reasons = new List<string>();
        if (root?.OthersCanWrite == true)
        {
            reasons.Add(SftpCodes.ReasonOthersWrite);
        }

        if (root?.GroupCanWrite == true)
        {
            reasons.Add(SftpCodes.ReasonGroupWrite);
        }

        StoragePreflight.AddPermissions(report, SftpStorageProvider.ProviderKind, reasons, SftpCodes.PermissionsBroad);
    }

    public async ValueTask DisposeAsync()
    {
        await _connect.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client is not null)
            {
                if (_client.IsConnected)
                {
                    _client.Disconnect();
                }

                _client.Dispose();
                _client = null;
            }
        }
        finally
        {
            _connect.Release();
        }

        _credentials.Dispose();
        _connect.Dispose();
    }

    internal string PathFor(string key)
    {
        StorageKey.Validate(key);
        foreach (var segment in key.Split(StorageKey.Separator))
        {
            if (segment.StartsWith(InternalPrefix, StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorKind.Permanent, SftpCodes.UnsupportedKey, "The storage key has a segment that Laganor reserves for its own files.");
            }
        }

        return Join(_settings.Root, key);
    }

    internal StorageException Map(Exception exception) => SftpErrors.Map(exception, _mismatch, _credentials.Secrets);

    private static string Join(string root, string relative) => (root == "/" ? "" : root) + "/" + relative;

    private static string ParentOf(string path)
    {
        var cut = path.LastIndexOf('/');
        return cut <= 0 ? "/" : path[..cut];
    }

    private static async Task<SftpFileAttributes?> StatPathAsync(SftpClient client, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await client.GetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    private static async Task<List<ISftpFile>> ListDirectoryAsync(SftpClient client, string directory, CancellationToken cancellationToken)
    {
        var entries = new List<ISftpFile>();
        try
        {
            await foreach (var entry in client.ListDirectoryAsync(directory, cancellationToken).ConfigureAwait(false))
            {
                entries.Add(entry);
            }
        }
        catch (SftpPathNotFoundException)
        {
            return [];
        }

        return entries;
    }

    private static async Task TryDeleteAsync(SftpClient client, string path)
    {
        try
        {
            if (client.IsConnected)
            {
                await client.DeleteFileAsync(path, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SshException or IOException or InvalidOperationException)
        {
            return;
        }
    }

    private static async Task TryDeleteDirectoryAsync(SftpClient client, string path)
    {
        try
        {
            await client.DeleteDirectoryAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SshException or IOException or InvalidOperationException)
        {
            return;
        }
    }

    private static async Task PublishAsync(SftpClient client, string partial, string path, CancellationToken cancellationToken)
    {
        try
        {
            client.RenameFile(partial, path, isPosix: true);
            return;
        }
        catch (Exception ex) when (ex is NotSupportedException or SshException && ex is not SftpPermissionDeniedException)
        {
            if (await StatPathAsync(client, path, cancellationToken).ConfigureAwait(false) is not null)
            {
                await client.DeleteFileAsync(path, cancellationToken).ConfigureAwait(false);
            }

            await client.RenameFileAsync(partial, path, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<SftpClient> ClientAsync(CancellationToken cancellationToken)
    {
        var current = _client;
        if (current is { IsConnected: true })
        {
            return current;
        }

        await _connect.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_client is { IsConnected: true })
            {
                return _client;
            }

            _client?.Dispose();
            _mismatch = null;
            var client = SftpConnector.Create(_settings, _credentials.Method, mismatch => _mismatch = mismatch);
            try
            {
                await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                client.Dispose();
                throw Map(ex);
            }

            _client = client;
            return client;
        }
        finally
        {
            _connect.Release();
        }
    }

    private async Task<T> GuardAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (StorageException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Map(ex);
        }
    }

    private async Task RequireRootAsync(SftpClient client, CancellationToken cancellationToken)
    {
        if (await StatPathAsync(client, _settings.Root, cancellationToken).ConfigureAwait(false) is not { IsDirectory: true })
        {
            throw new StorageException(StorageErrorKind.Transient, SftpCodes.RootMissing, "The root folder does not exist on the SFTP server.");
        }
    }

    private async Task EnsureDirectoryAsync(SftpClient client, string directory, CancellationToken cancellationToken)
    {
        if (directory == _settings.Root || directory == "/")
        {
            return;
        }

        var relative = directory[(_settings.Root == "/" ? 1 : _settings.Root.Length + 1)..];
        var current = _settings.Root == "/" ? "" : _settings.Root;
        foreach (var segment in relative.Split('/'))
        {
            current += "/" + segment;
            var attributes = await StatPathAsync(client, current, cancellationToken).ConfigureAwait(false);
            if (attributes is { IsDirectory: true })
            {
                continue;
            }

            if (attributes is not null)
            {
                throw new StorageException(StorageErrorKind.Permanent, SftpCodes.UnsupportedKey, "A segment of the storage key is already used by an object.");
            }

            try
            {
                await client.CreateDirectoryAsync(current, cancellationToken).ConfigureAwait(false);
            }
            catch (SshException)
            {
                if (await StatPathAsync(client, current, cancellationToken).ConfigureAwait(false) is not { IsDirectory: true })
                {
                    throw;
                }
            }
        }
    }

    private async Task RemoveEmptyParentsAsync(SftpClient client, string directory, CancellationToken cancellationToken)
    {
        var current = directory;
        while (current.Length > _settings.Root.Length && current.StartsWith(_settings.Root, StringComparison.Ordinal))
        {
            var entries = await ListDirectoryAsync(client, current, cancellationToken).ConfigureAwait(false);
            if (entries.Any(e => e.Name is not "." and not ".."))
            {
                return;
            }

            try
            {
                await client.DeleteDirectoryAsync(current, cancellationToken).ConfigureAwait(false);
            }
            catch (SshException)
            {
                return;
            }

            current = ParentOf(current);
        }
    }

    private async Task<long?> FreeBytesAsync(SftpClient client, CancellationToken cancellationToken)
    {
        try
        {
            var status = await client.GetStatusAsync(_settings.Root, cancellationToken).ConfigureAwait(false);
            return checked((long)(status.AvailableBlocks * status.BlockSize));
        }
        catch (Exception ex) when (ex is NotSupportedException or SshException or OverflowException)
        {
            return null;
        }
    }

    private async Task CleanupPartialsOnceAsync(SftpClient client, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _partialsCleaned, 1) != 0)
        {
            return;
        }

        var cutoff = _time.GetUtcNow().UtcDateTime - PartialFileAge;
        var pending = new Stack<string>();
        pending.Push(_settings.Root);
        var visited = 0;
        while (pending.Count > 0 && visited++ < 10_000)
        {
            var directory = pending.Pop();
            foreach (var entry in await ListDirectoryAsync(client, directory, cancellationToken).ConfigureAwait(false))
            {
                if (entry.Name is "." or ".." || entry.IsSymbolicLink)
                {
                    continue;
                }

                if (entry.IsDirectory)
                {
                    pending.Push(directory + "/" + entry.Name);
                }
                else if (entry.Name.StartsWith(PartialPrefix, StringComparison.Ordinal) && entry.LastWriteTimeUtc < cutoff)
                {
                    await TryDeleteAsync(client, directory + "/" + entry.Name).ConfigureAwait(false);
                }
            }
        }
    }

    private string? KeyOf(string path)
    {
        var prefix = _settings.Root == "/" ? "/" : _settings.Root + "/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var key = path[prefix.Length..];
        return StorageKey.IsValid(key) ? key : null;
    }

    private sealed class MappedStream(SftpFileStream inner, SftpBackupStorage owner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return inner.Read(buffer, offset, count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw owner.Map(ex);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw owner.Map(ex);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
