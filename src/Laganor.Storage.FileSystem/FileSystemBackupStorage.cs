using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Laganor.Core.Platform;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;

namespace Laganor.Storage.FileSystem;

public sealed class FileSystemBackupStorage : IBackupStorage, IStorageInspector
{
    public const string PartialPrefix = ".laganor-partial-";
    public const string ProbeDirectory = ".laganor-probe";
    public const string InternalPrefix = ".laganor-";
    public const int ProbeSize = 1024 * 1024;

    private const int DiskFullWindows = unchecked((int)0x80070070);
    private const int HandleDiskFullWindows = unchecked((int)0x80070027);
    private const int DiskFullUnix = 28;
    private const int PublishAttempts = 8;

    private static readonly TimeSpan _publishRetryDelay = TimeSpan.FromMilliseconds(25);

    private static readonly EnumerationOptions _caseInsensitiveLookup = new()
    {
        MatchCasing = MatchCasing.CaseInsensitive,
        MatchType = MatchType.Simple,
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
    };

    private static readonly EnumerationOptions _listing = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        ReturnSpecialDirectories = false,
    };

    private readonly string _root;
    private readonly string _rootWithSeparator;
    private readonly FileSystemStorageOptions _options;
    private readonly IStorageFileSystem _platform;
    private readonly TimeProvider _time;
    private int _partialsCleaned;

    public FileSystemBackupStorage(string root, FileSystemStorageOptions options, IStorageFileSystem platform, TimeProvider time)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(time);
        if (!FileSystemStorageProvider.IsUsableRoot(root))
        {
            throw new StorageException(StorageErrorKind.Permanent, FileSystemCodes.RootNotAbsolute, "The storage root must be an absolute path.");
        }

        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _rootWithSeparator = _root + Path.DirectorySeparatorChar;
        _options = options;
        _platform = platform;
        _time = time;
        Capabilities = CapabilitiesFor(options.VerifyReadBack);
    }

    public string Root => _root;

    public StorageCapabilities Capabilities { get; }

    public static StorageCapabilities CapabilitiesFor(bool verifyReadBack) => new()
    {
        AtomicPublish = true,
        SupportsImmutability = false,
        MaxObjectSizeBytes = null,
        StronglyConsistentListing = true,
        SupportsRangedReads = true,
        ReportsChecksum = verifyReadBack,
        ChecksumAlgorithm = verifyReadBack ? ContentHash.Sha256 : null,
    };

    public async Task<StoredObject> PutAsync(
        string key,
        Stream content,
        StoragePutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = PathFor(key);
        return await GuardAsync(async () =>
        {
            RequireRoot();
            CleanupPartialsOnce();
            var directory = Path.GetDirectoryName(path)!;
            EnsureDirectory(directory);
            var partial = Path.Combine(directory, PartialPrefix + Guid.NewGuid().ToString("N"));
            try
            {
                await WritePartialAsync(partial, directory, content, cancellationToken).ConfigureAwait(false);
                ContentHash? checksum = null;
                if (_options.VerifyReadBack)
                {
                    checksum = new ContentHash(ContentHash.Sha256, await HashFileAsync(partial, cancellationToken).ConfigureAwait(false));
                }

                cancellationToken.ThrowIfCancellationRequested();
                RefuseLink(path);
                await PublishAsync(partial, path, cancellationToken).ConfigureAwait(false);
                var info = new FileInfo(path);
                return new StoredObject(key, info.Length, info.LastWriteTimeUtc) { Checksum = checksum };
            }
            catch
            {
                TryDeleteFile(partial);
                throw;
            }
        }).ConfigureAwait(false);
    }

    public Task<Stream> OpenReadAsync(string key, long offset = 0, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var path = PathFor(key);
        return GuardAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireRoot();
            VerifyExistingComponents(path);
            if (!File.Exists(path))
            {
                throw NotFound(key);
            }

            var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                BufferSize = 0,
            });
            if (offset > 0)
            {
                stream.Seek(Math.Min(offset, stream.Length), SeekOrigin.Begin);
            }

            return Task.FromResult<Stream>(stream);
        });
    }

    public Task<StoredObject?> StatAsync(string key, CancellationToken cancellationToken = default)
    {
        var path = PathFor(key);
        return GuardAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireRoot();
            VerifyExistingComponents(path);
            var info = new FileInfo(path);
            return Task.FromResult(info.Exists ? new StoredObject(key, info.Length, info.LastWriteTimeUtc) : null);
        });
    }

    public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        StorageKey.ValidatePrefix(prefix);
        await Task.Yield();
        RequireRoot();
        var cut = prefix.LastIndexOf(StorageKey.Separator);
        var start = cut < 0 ? _root : Path.Combine(_root, prefix[..cut].Replace(StorageKey.Separator, Path.DirectorySeparatorChar));
        if (!Directory.Exists(start)
            || (cut >= 0 && (!IsInsideRoot(Path.GetFullPath(start)) || ComponentsBelowRoot(Path.GetFullPath(start)).Any(IsLink))))
        {
            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(start);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            List<FileSystemInfo> entries;
            try
            {
                entries = [.. new DirectoryInfo(directory).EnumerateFileSystemInfos("*", _listing)];
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw StorageException.Classify(ex);
            }

            foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (entry.LinkTarget is not null || entry.Name.StartsWith(InternalPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    pending.Push(entry.FullName);
                    continue;
                }

                var key = KeyOf(entry.FullName);
                if (key is null || !key.StartsWith(prefix, StringComparison.Ordinal) || entry is not FileInfo file)
                {
                    continue;
                }

                yield return new StoredObject(key, file.Length, file.LastWriteTimeUtc);
            }
        }
    }

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var path = PathFor(key);
        return GuardAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireRoot();
            VerifyExistingComponents(path);
            if (!File.Exists(path))
            {
                return Task.FromResult(false);
            }

            File.Delete(path);
            RemoveEmptyParents(Path.GetDirectoryName(path)!);
            return Task.FromResult(true);
        });
    }

    public async Task<StorageProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_root))
        {
            return StorageProbeResult.Failed(FileSystemCodes.RootMissing, "The storage root does not exist or is not reachable.");
        }

        var result = new StorageProbeResult { Reachable = true, FreeBytes = SafeFreeSpace() };
        var key = $"{ProbeDirectory}/{Guid.NewGuid():N}";
        var payload = RandomNumberGenerator.GetBytes(ProbeSize);
        result = result with { ProbeBytes = payload.Length };
        try
        {
            var directory = Path.Combine(_root, ProbeDirectory);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, StorageKey.NameOf(key));
            await File.WriteAllBytesAsync(path, payload, cancellationToken).ConfigureAwait(false);
            result = result with { CanWrite = true };
            var read = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            result = result with { CanRead = read.AsSpan().SequenceEqual(payload) };
            File.Delete(path);
            TryDeleteDirectory(directory);
            result = result with { CanDelete = !File.Exists(path) };
            return result.CanRead ? result : result with { ErrorCode = StorageErrorCodes.IntegrityMismatch };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return result with { ErrorCode = StorageException.Classify(ex).Code, Detail = ex.Message };
        }
    }

    public Task<StorageProtectionFacts> ReadProtectionAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(StorageProtectionFacts.NotSupported with { Reachable = Directory.Exists(_root) });

    public Task InspectAsync(StorageInspectionContext context, PreflightReportBuilder report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);
        report.Add(StorageCheckKinds.Protection, CheckStatus.Ok, StorageFindings.ProtectionNotSupported);
        StoragePreflight.AddPermissions(report, FileSystemStorageProvider.ProviderKind, SafeBroadWriters());
        return Task.CompletedTask;
    }

    public int CleanupPartialFiles(TimeSpan olderThan)
    {
        if (!Directory.Exists(_root))
        {
            return 0;
        }

        var cutoff = _time.GetUtcNow().UtcDateTime - olderThan;
        var removed = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(_root));
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = [.. directory.EnumerateFileSystemInfos("*", _listing)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null)
                {
                    continue;
                }

                if (entry is DirectoryInfo child)
                {
                    pending.Push(child);
                }
                else if (entry.Name.StartsWith(PartialPrefix, StringComparison.Ordinal) && entry.LastWriteTimeUtc < cutoff)
                {
                    if (TryDeleteFile(entry.FullName))
                    {
                        removed++;
                    }
                }
            }
        }

        return removed;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal string PathFor(string key)
    {
        StorageKey.Validate(key);
        foreach (var segment in key.Split(StorageKey.Separator))
        {
            if (!StorageKey.IsPortableSegment(segment) || segment.StartsWith(InternalPrefix, StringComparison.Ordinal))
            {
                throw new StorageException(
                    StorageErrorKind.Permanent,
                    FileSystemCodes.UnsupportedKey,
                    "The storage key has a segment that cannot be stored on a file system portably.");
            }
        }

        var full = Path.GetFullPath(Path.Combine(_root, key.Replace(StorageKey.Separator, Path.DirectorySeparatorChar)));
        if (!IsInsideRoot(full))
        {
            throw new StorageException(StorageErrorKind.Permanent, FileSystemCodes.EscapesRoot, "The storage key leads outside the storage root.");
        }

        return full;
    }

    private static StorageException NotFound(string key)
        => new(StorageErrorKind.NotFound, StorageErrorCodes.NotFound, $"Object '{key}' does not exist.");

    private static bool IsLink(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.Exists && info.LinkTarget is not null;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = ex;
        }
    }

    private static async Task<T> GuardAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (StorageException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Translate(ex);
        }
    }

    private static StorageException Translate(Exception exception) => exception switch
    {
        PathTooLongException => new StorageException(StorageErrorKind.Permanent, FileSystemCodes.PathTooLong, exception.Message, exception),
        IOException io when io.HResult is DiskFullWindows or HandleDiskFullWindows or DiskFullUnix
            => new StorageException(StorageErrorKind.Permanent, FileSystemCodes.DiskFull, exception.Message, exception),
        _ => StorageException.Classify(exception),
    };

    private bool IsInsideRoot(string fullPath)
        => fullPath.StartsWith(_rootWithSeparator, StringComparison.Ordinal);

    private string? KeyOf(string fullPath)
    {
        if (!IsInsideRoot(fullPath))
        {
            return null;
        }

        var key = fullPath[_rootWithSeparator.Length..].Replace(Path.DirectorySeparatorChar, StorageKey.Separator);
        return StorageKey.IsValid(key) ? key : null;
    }

    private void RequireRoot()
    {
        if (!Directory.Exists(_root))
        {
            throw new StorageException(
                StorageErrorKind.Transient,
                FileSystemCodes.RootMissing,
                "The storage root does not exist or is not reachable.");
        }
    }

    private long? SafeFreeSpace()
    {
        try
        {
            return _platform.TryGetAvailableFreeSpace(_root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private IReadOnlyList<string> SafeBroadWriters()
    {
        try
        {
            return _platform.BroadWriters(_root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            return [];
        }
    }

    private void CleanupPartialsOnce()
    {
        if (Interlocked.Exchange(ref _partialsCleaned, 1) == 0)
        {
            CleanupPartialFiles(_options.PartialFileAge);
        }
    }

    private IEnumerable<string> ComponentsBelowRoot(string path)
    {
        var relative = path[_rootWithSeparator.Length..];
        var current = _root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            yield return current;
        }
    }

    private void VerifyExistingComponents(string path)
    {
        foreach (var component in ComponentsBelowRoot(path))
        {
            var isDirectory = Directory.Exists(component);
            if (!isDirectory && !File.Exists(component))
            {
                CheckCaseCollision(component);
                return;
            }

            CheckComponent(component);
            if (!isDirectory)
            {
                return;
            }
        }
    }

    private void EnsureDirectory(string directory)
    {
        if (string.Equals(directory, _root, StringComparison.Ordinal))
        {
            return;
        }

        foreach (var component in ComponentsBelowRoot(directory))
        {
            if (Directory.Exists(component))
            {
                CheckComponent(component);
                continue;
            }

            if (File.Exists(component))
            {
                throw new StorageException(
                    StorageErrorKind.Permanent,
                    FileSystemCodes.UnsupportedKey,
                    "A segment of the storage key is already used by an object.");
            }

            CheckCaseCollision(component);
            Directory.CreateDirectory(component);
            TryRestrict(_platform.RestrictNewDirectory, component);
        }
    }

    private static void CheckComponent(string component)
    {
        RefuseLink(component);
        CheckCaseCollision(component);
    }

    private static void RefuseLink(string component)
    {
        if (IsLink(component))
        {
            throw new StorageException(
                StorageErrorKind.Permanent,
                FileSystemCodes.LinkRefused,
                "The storage key passes through a symbolic link or junction, which is not followed.");
        }
    }

    private static void CheckCaseCollision(string component)
    {
        var parent = Path.GetDirectoryName(component);
        var name = Path.GetFileName(component);
        if (parent is null || !Directory.Exists(parent))
        {
            return;
        }

        foreach (var sibling in Directory.EnumerateFileSystemEntries(parent, name, _caseInsensitiveLookup))
        {
            if (!string.Equals(Path.GetFileName(sibling), name, StringComparison.Ordinal))
            {
                throw new StorageException(
                    StorageErrorKind.Permanent,
                    FileSystemCodes.CaseCollision,
                    "Another object or folder differs from this storage key only in letter case.");
            }
        }
    }

    private async Task WritePartialAsync(string partial, string directory, Stream content, CancellationToken cancellationToken)
    {
        FileStream file;
        try
        {
            file = OpenPartial(partial);
        }
        catch (DirectoryNotFoundException)
        {
            EnsureDirectory(directory);
            file = OpenPartial(partial);
        }

        await using (file.ConfigureAwait(false))
        {
            TryRestrict(_platform.RestrictNewFile, partial);
            await content.CopyToAsync(file, _options.BufferSize, cancellationToken).ConfigureAwait(false);
            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }
    }

    private static async Task PublishAsync(string partial, string path, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(partial, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < PublishAttempts && ex is IOException or UnauthorizedAccessException && File.Exists(partial))
            {
                await Task.Delay(_publishRetryDelay * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static FileStream OpenPartial(string partial) => new(partial, new FileStreamOptions
    {
        Mode = FileMode.CreateNew,
        Access = FileAccess.Write,
        Share = FileShare.None,
        Options = FileOptions.Asynchronous,
        BufferSize = 0,
    });

    private static void TryRestrict(Action<string> restrict, string path)
    {
        try
        {
            restrict(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            _ = ex;
        }
    }

    private void RemoveEmptyParents(string directory)
    {
        var current = directory;
        while (IsInsideRoot(current))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(current).Any())
                {
                    return;
                }

                Directory.Delete(current, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }

            current = Path.GetDirectoryName(current)!;
        }
    }
}
