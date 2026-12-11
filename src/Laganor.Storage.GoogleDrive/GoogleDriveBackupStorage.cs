using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;

namespace Laganor.Storage.GoogleDrive;

public sealed class GoogleDriveBackupStorage : IBackupStorage, IStorageInspector
{
    public const string InternalPrefix = ".laganor-";
    public const string ProbePrefix = ".laganor-probe-";
    public const int ProbeSize = 1024 * 1024;
    public const int DefaultChunkSize = 8 * 1024 * 1024;
    public const int ChunkMultiple = 256 * 1024;
    public const long MaxObjectSize = 5L * 1024 * 1024 * 1024 * 1024;

    private static readonly TimeSpan _skewLimit = TimeSpan.FromMinutes(5);

    private readonly GoogleDriveSettings _settings;
    private readonly GoogleDriveApi _api;
    private readonly GoogleDriveCredentials _credentials;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _folders = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _folderGate = new(1, 1);

    internal GoogleDriveBackupStorage(GoogleDriveSettings settings, GoogleDriveApi api, GoogleDriveCredentials credentials, TimeProvider time)
    {
        _settings = settings;
        _api = api;
        _credentials = credentials;
        _time = time;
    }

    public StorageCapabilities Capabilities { get; } = CapabilitiesFor();

    internal int ChunkSize { get; init; } = DefaultChunkSize;

    public static StorageCapabilities CapabilitiesFor() => new()
    {
        AtomicPublish = true,
        SupportsImmutability = false,
        MaxObjectSizeBytes = MaxObjectSize,
        StronglyConsistentListing = false,
        SupportsRangedReads = true,
        ReportsChecksum = true,
        ChecksumAlgorithm = ContentHash.Sha256,
    };

    public async Task<StoredObject> PutAsync(string key, Stream content, StoragePutOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var (directory, name) = Split(key);
        var parents = await FolderAsync(directory, create: true, cancellationToken).ConfigureAwait(false);
        (DriveItem Item, string Sha256) uploaded;
        try
        {
            uploaded = await UploadAsync(parents![0], name, content, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.Kind == StorageErrorKind.NotFound)
        {
            _folders.Clear();
            throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.RequestFailed, "A Google Drive folder that Laganor remembered is gone; the next attempt looks it up again.", ex);
        }

        await KeepNewestAsync(parents, name, cancellationToken).ConfigureAwait(false);
        return new StoredObject(key, uploaded.Item.Size, uploaded.Item.Modified) { Checksum = new ContentHash(ContentHash.Sha256, uploaded.Sha256) };
    }

    public async Task<Stream> OpenReadAsync(string key, long offset = 0, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var file = await FindAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.NotFound, StorageErrorCodes.NotFound, $"Object '{key}' does not exist.");
        if (offset >= file.Size)
        {
            return new MemoryStream([], writable: false);
        }

        return await _api.DownloadAsync(file.Id, offset, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StoredObject?> StatAsync(string key, CancellationToken cancellationToken = default)
    {
        var file = await FindAsync(key, cancellationToken).ConfigureAwait(false);
        return file is null ? null : ObjectOf(key, file);
    }

    public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        StorageKey.ValidatePrefix(prefix);
        var cut = prefix.LastIndexOf(StorageKey.Separator);
        var start = cut < 0 ? [] : prefix[..cut].Split(StorageKey.Separator);
        var folders = await FolderAsync(start, create: false, cancellationToken).ConfigureAwait(false);
        if (folders is null)
        {
            yield break;
        }

        var pending = new Stack<(string Path, IReadOnlyList<string> Ids)>();
        pending.Push((string.Join(StorageKey.Separator, start), folders));
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (path, ids) = pending.Pop();
            var children = new List<DriveItem>();
            await foreach (var item in _api.ListAsync(GoogleDriveApi.InParents(ids) + " and trashed = false", cancellationToken).ConfigureAwait(false))
            {
                children.Add(item);
            }

            foreach (var group in children.Where(c => c.IsFolder && !c.Name.StartsWith(InternalPrefix, StringComparison.Ordinal)).GroupBy(c => c.Name, StringComparer.Ordinal).OrderByDescending(g => g.Key, StringComparer.Ordinal))
            {
                pending.Push((Join(path, group.Key), [.. Oldest(group).Select(f => f.Id)]));
            }

            foreach (var group in children.Where(c => !c.IsFolder && !c.Name.StartsWith(InternalPrefix, StringComparison.Ordinal)).GroupBy(c => c.Name, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var key = Join(path, group.Key);
                if (StorageKey.IsValid(key) && key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    yield return ObjectOf(key, Newest(group));
                }
            }
        }
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var (directory, name) = Split(key);
        var parents = await FolderAsync(directory, create: false, cancellationToken).ConfigureAwait(false);
        if (parents is null)
        {
            return false;
        }

        var deleted = false;
        foreach (var file in await FilesAsync(parents, name, cancellationToken).ConfigureAwait(false))
        {
            deleted |= await _api.DeleteAsync(file.Id, _settings.DeleteMode, cancellationToken).ConfigureAwait(false);
        }

        return deleted;
    }

    public async Task<StorageProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> root;
        DriveAbout about;
        try
        {
            await _api.RequireDriveAsync(cancellationToken).ConfigureAwait(false);
            about = await _api.AboutAsync(cancellationToken).ConfigureAwait(false);
            root = (await FolderAsync([], create: true, cancellationToken).ConfigureAwait(false))!;
        }
        catch (StorageException ex)
        {
            return StorageProbeResult.Failed(ex.Code, ex.Message, reachable: ex.Kind != StorageErrorKind.Transient);
        }

        var result = new StorageProbeResult { Reachable = true, ProbeBytes = ProbeSize, FreeBytes = about.FreeBytes };
        DriveItem? written = null;
        try
        {
            var payload = RandomNumberGenerator.GetBytes(ProbeSize);
            var before = _time.GetUtcNow();
            written = (await UploadAsync(root[0], ProbePrefix + Guid.NewGuid().ToString("N"), new MemoryStream(payload, writable: false), cancellationToken).ConfigureAwait(false)).Item;
            var after = _time.GetUtcNow();
            result = result with { CanWrite = true, ClockSkew = before + ((after - before) / 2) - written.Created };
            var stream = await _api.DownloadAsync(written.Id, 0, cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                result = result with { CanRead = copy.ToArray().AsSpan().SequenceEqual(payload) };
            }

            var removed = await _api.DeleteAsync(written.Id, _settings.DeleteMode, cancellationToken).ConfigureAwait(false);
            written = null;
            result = result with { CanDelete = removed };
            return result.CanRead ? result : result with { ErrorCode = StorageErrorCodes.IntegrityMismatch };
        }
        catch (StorageException ex)
        {
            return result with { ErrorCode = ex.Code, Detail = ex.Message };
        }
        finally
        {
            if (written is not null)
            {
                try
                {
                    await _api.DeleteAsync(written.Id, _settings.DeleteMode, CancellationToken.None).ConfigureAwait(false);
                }
                catch (StorageException)
                {
                }
            }
        }
    }

    public Task<StorageProtectionFacts> ReadProtectionAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(StorageProtectionFacts.NotSupported with { Reachable = true });

    public async Task InspectAsync(StorageInspectionContext context, PreflightReportBuilder report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);
        report.Add(StorageCheckKinds.Protection, CheckStatus.Ok, StorageFindings.ProtectionNotSupported);
        StoragePreflight.AddClock(report, context.Probe.ClockSkew, _skewLimit);
        var reasons = new List<string>();
        if (await FolderAsync([], create: false, cancellationToken).ConfigureAwait(false) is { } root)
        {
            foreach (var id in root)
            {
                IReadOnlyList<string> types;
                try
                {
                    types = await _api.PermissionTypesAsync(id, cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException ex) when (ex.Kind is StorageErrorKind.Permanent or StorageErrorKind.NotFound)
                {
                    continue;
                }

                if (types.Contains("anyone") && !reasons.Contains(GoogleDriveCodes.ReasonAnyone))
                {
                    reasons.Add(GoogleDriveCodes.ReasonAnyone);
                }

                if (types.Contains("domain") && !reasons.Contains(GoogleDriveCodes.ReasonDomain))
                {
                    reasons.Add(GoogleDriveCodes.ReasonDomain);
                }
            }
        }

        StoragePreflight.AddPermissions(report, GoogleDriveStorageProvider.ProviderKind, reasons, GoogleDriveCodes.FolderShared);
    }

    internal async Task RemoveFolderAsync(CancellationToken cancellationToken)
    {
        var root = await FolderAsync([], create: false, cancellationToken).ConfigureAwait(false) ?? [];
        var folders = new List<string>(root);
        var pending = new Queue<string>(root);
        while (pending.TryDequeue(out var folder))
        {
            await foreach (var item in _api.ListAsync(GoogleDriveApi.InParents([folder]) + " and trashed = false", cancellationToken).ConfigureAwait(false))
            {
                if (item.IsFolder)
                {
                    folders.Add(item.Id);
                    pending.Enqueue(item.Id);
                }
                else
                {
                    await _api.DeleteAsync(item.Id, GoogleDriveDeleteMode.Delete, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        for (var index = folders.Count - 1; index >= 0; index--)
        {
            await _api.DeleteAsync(folders[index], GoogleDriveDeleteMode.Delete, cancellationToken).ConfigureAwait(false);
        }

        _folders.Clear();
    }

    public ValueTask DisposeAsync()
    {
        _credentials.Dispose();
        _folderGate.Dispose();
        return ValueTask.CompletedTask;
    }

    internal static (string[] Directory, string Name) Split(string key)
    {
        StorageKey.Validate(key);
        var segments = key.Split(StorageKey.Separator);
        if (segments.Any(s => s.StartsWith(InternalPrefix, StringComparison.Ordinal)))
        {
            throw new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.UnsupportedKey, "The storage key has a segment that Laganor reserves for its own files.");
        }

        return (segments[..^1], segments[^1]);
    }

    private static string Join(string path, string name) => path.Length == 0 ? name : path + StorageKey.Separator + name;

    private static StoredObject ObjectOf(string key, DriveItem file)
        => new(key, file.Size, file.Modified) { Checksum = file.Sha256 is { Length: > 0 } sha ? new ContentHash(ContentHash.Sha256, sha) : null };

    private static IEnumerable<DriveItem> Oldest(IEnumerable<DriveItem> items)
        => items.OrderBy(i => i.Created).ThenBy(i => i.Id, StringComparer.Ordinal);

    private static DriveItem Newest(IEnumerable<DriveItem> items)
        => items.OrderByDescending(i => i.Created).ThenByDescending(i => i.Id, StringComparer.Ordinal).First();

    private async Task<DriveItem?> FindAsync(string key, CancellationToken cancellationToken)
    {
        var (directory, name) = Split(key);
        var parents = await FolderAsync(directory, create: false, cancellationToken).ConfigureAwait(false);
        if (parents is null)
        {
            return null;
        }

        var files = await FilesAsync(parents, name, cancellationToken).ConfigureAwait(false);
        return files.Count == 0 ? null : Newest(files);
    }

    private async Task<List<DriveItem>> FilesAsync(IReadOnlyList<string> parents, string name, CancellationToken cancellationToken)
    {
        var files = new List<DriveItem>();
        var query = "name = " + GoogleDriveApi.Quote(name) + " and mimeType != " + GoogleDriveApi.Quote(GoogleDriveApi.FolderMime) + " and trashed = false and " + GoogleDriveApi.InParents(parents);
        await foreach (var item in _api.ListAsync(query, cancellationToken).ConfigureAwait(false))
        {
            files.Add(item);
        }

        return files;
    }

    private async Task KeepNewestAsync(IReadOnlyList<string> parents, string name, CancellationToken cancellationToken)
    {
        var files = await FilesAsync(parents, name, cancellationToken).ConfigureAwait(false);
        if (files.Count < 2)
        {
            return;
        }

        var newest = Newest(files);
        foreach (var older in files.Where(f => f.Id != newest.Id))
        {
            await _api.DeleteAsync(older.Id, _settings.DeleteMode, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<string>?> FolderAsync(IReadOnlyList<string> directory, bool create, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> current = [_api.RootId];
        var path = "";
        foreach (var segment in _settings.Folder.Concat(directory))
        {
            path = path + "/" + segment;
            if (_folders.TryGetValue(path, out var cached))
            {
                current = cached;
                continue;
            }

            var found = await FoldersAsync(current, segment, cancellationToken).ConfigureAwait(false);
            if (found.Count == 0)
            {
                if (!create)
                {
                    return null;
                }

                found = await CreateFolderAsync(current, segment, cancellationToken).ConfigureAwait(false);
            }

            _folders[path] = found;
            current = found;
        }

        return current;
    }

    private async Task<IReadOnlyList<string>> FoldersAsync(IReadOnlyList<string> parents, string name, CancellationToken cancellationToken)
    {
        var folders = new List<DriveItem>();
        var query = "name = " + GoogleDriveApi.Quote(name) + " and mimeType = " + GoogleDriveApi.Quote(GoogleDriveApi.FolderMime) + " and trashed = false and " + GoogleDriveApi.InParents(parents);
        await foreach (var item in _api.ListAsync(query, cancellationToken).ConfigureAwait(false))
        {
            folders.Add(item);
        }

        return [.. Oldest(folders).Select(f => f.Id)];
    }

    private async Task<IReadOnlyList<string>> CreateFolderAsync(IReadOnlyList<string> parents, string name, CancellationToken cancellationToken)
    {
        await _folderGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = await FoldersAsync(parents, name, cancellationToken).ConfigureAwait(false);
            if (existing.Count > 0)
            {
                return existing;
            }

            var created = await _api.CreateFolderAsync(name, parents[0], cancellationToken).ConfigureAwait(false);
            var all = await FoldersAsync(parents, name, cancellationToken).ConfigureAwait(false);
            return all.Count == 0 ? [created.Id] : all.Contains(created.Id) ? all : [.. all, created.Id];
        }
        finally
        {
            _folderGate.Release();
        }
    }

    private async Task<(DriveItem Item, string Sha256)> UploadAsync(string parent, string name, Stream content, CancellationToken cancellationToken)
    {
        var chunkSize = Math.Max(ChunkMultiple, ChunkSize / ChunkMultiple * ChunkMultiple);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var session = await _api.StartUploadAsync(name, parent, cancellationToken).ConfigureAwait(false);
        var current = ArrayPool<byte>.Shared.Rent(chunkSize);
        var next = ArrayPool<byte>.Shared.Rent(chunkSize);
        var completed = false;
        try
        {
            var currentLength = await FillAsync(content, current, chunkSize, cancellationToken).ConfigureAwait(false);
            long offset = 0;
            DriveItem? item = null;
            while (item is null)
            {
                var nextLength = currentLength == chunkSize ? await FillAsync(content, next, chunkSize, cancellationToken).ConfigureAwait(false) : 0;
                var last = nextLength == 0;
                sha256.AppendData(current, 0, currentLength);
                md5.AppendData(current, 0, currentLength);
                if (offset + currentLength > MaxObjectSize)
                {
                    throw new StorageException(StorageErrorKind.Permanent, StorageErrorCodes.ObjectTooLarge, "The object is larger than Google Drive accepts.");
                }

                item = await _api.UploadChunkAsync(session, current.AsMemory(0, currentLength), offset, last ? offset + currentLength : null, cancellationToken).ConfigureAwait(false);
                if (item is null && last)
                {
                    throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.RequestFailed, "Google Drive did not finish the upload.");
                }

                offset += currentLength;
                (current, next) = (next, current);
                currentLength = nextLength;
            }

            var localSha = Convert.ToHexStringLower(sha256.GetHashAndReset());
            var localMd5 = Convert.ToHexStringLower(md5.GetHashAndReset());
            if ((item.Sha256 is { Length: > 0 } remoteSha && !string.Equals(remoteSha, localSha, StringComparison.OrdinalIgnoreCase))
                || (item.Md5 is { Length: > 0 } remoteMd5 && !string.Equals(remoteMd5, localMd5, StringComparison.OrdinalIgnoreCase))
                || item.Size != offset)
            {
                await _api.DeleteAsync(item.Id, _settings.DeleteMode, CancellationToken.None).ConfigureAwait(false);
                throw new StorageException(StorageErrorKind.Transient, StorageErrorCodes.IntegrityMismatch, "Google Drive stored different bytes than were uploaded.");
            }

            completed = true;
            return (item with { Sha256 = localSha }, localSha);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(current, clearArray: true);
            ArrayPool<byte>.Shared.Return(next, clearArray: true);
            if (!completed)
            {
                await _api.CancelUploadAsync(session).ConfigureAwait(false);
            }
        }
    }

    private static async Task<int> FillAsync(Stream content, byte[] buffer, int size, CancellationToken cancellationToken)
    {
        var filled = 0;
        while (filled < size)
        {
            var read = await content.ReadAsync(buffer.AsMemory(filled, size - filled), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            filled += read;
        }

        return filled;
    }
}
