using System.Text.Json.Nodes;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.FileSystem.Tests;

public sealed class FileSystemBackupStorageTests : IDisposable
{
    private readonly TempRoot _temp = new();
    private readonly string _root;

    public FileSystemBackupStorageTests()
    {
        _root = Path.Combine(_temp.Path, "root");
        Directory.CreateDirectory(_root);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private FileSystemBackupStorage Create(FileSystemStorageOptions? options = null, TimeProvider? time = null)
        => new(_root, options ?? new FileSystemStorageOptions(), Platforms.Current(), time ?? TimeProvider.System);

    [Fact]
    public async Task PutWritesAPartialFileInTheTargetDirectoryAndRenamesItAtTheEnd()
    {
        var storage = Create();
        var finalPath = Path.Combine(_root, "erp", "Sales", "data.bin");
        string[]? partialsDuringUpload = null;
        var finalExistedDuringUpload = true;
        var source = new NonSeekableStream(TestData.Bytes(400_000), maxRead: 65536, failAfter: 200_000, onFailPoint: () =>
        {
            partialsDuringUpload = Directory.GetFiles(Path.GetDirectoryName(finalPath)!, FileSystemBackupStorage.PartialPrefix + "*");
            finalExistedDuringUpload = File.Exists(finalPath);
        });

        await storage.PutAsync("erp/Sales/data.bin", source, cancellationToken: Token);

        Assert.NotNull(partialsDuringUpload);
        Assert.Single(partialsDuringUpload);
        Assert.False(finalExistedDuringUpload);
        Assert.True(File.Exists(finalPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(finalPath)!, FileSystemBackupStorage.PartialPrefix + "*"));
    }

    [Fact]
    public async Task PartialFilesOfACrashedRunAreRemovedByTheNextPutAndNeverListed()
    {
        var folder = Path.Combine(_root, "erp", "Sales");
        Directory.CreateDirectory(folder);
        var stale = Path.Combine(folder, FileSystemBackupStorage.PartialPrefix + "0001");
        var fresh = Path.Combine(folder, FileSystemBackupStorage.PartialPrefix + "0002");
        await File.WriteAllTextAsync(stale, "old", Token);
        await File.WriteAllTextAsync(fresh, "new", Token);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-3));
        var storage = Create();

        var listedBefore = new List<StoredObject>();
        await foreach (var item in storage.ListAsync("", Token))
        {
            listedBefore.Add(item);
        }

        await storage.PutAsync("erp/other", new MemoryStream([1]), cancellationToken: Token);

        Assert.Empty(listedBefore);
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Theory]
    [InlineData("erp/CON")]
    [InlineData("erp/con.txt")]
    [InlineData("erp/LPT1/x")]
    [InlineData("erp/trailing.")]
    [InlineData("erp/trailing ")]
    [InlineData("erp/a:b")]
    [InlineData("erp/a*b")]
    [InlineData("erp/a?b")]
    [InlineData("erp/a|b")]
    [InlineData("erp/.laganor-partial-x")]
    [InlineData(".laganor-probe/x")]
    public async Task KeysThatAreNotPortableOnFileSystemsAreRefused(string key)
    {
        var storage = Create();

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync(key, new MemoryStream([1]), cancellationToken: Token));

        Assert.Equal(FileSystemCodes.UnsupportedKey, ex.Code);
        Assert.Equal(StorageErrorKind.Permanent, ex.Kind);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task ADirectoryLinkInsideTheRootIsNotFollowed()
    {
        var outside = Path.Combine(_temp.Path, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "outside the root", Token);
        if (!Platforms.TryCreateDirectoryLink(Path.Combine(_root, "linked"), outside))
        {
            Assert.Skip("This account cannot create directory links here.");
        }

        var storage = Create();

        var write = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("linked/new.bin", new MemoryStream([1]), cancellationToken: Token));
        var read = await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync("linked/secret.txt", 0, Token));
        var delete = await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync("linked/secret.txt", Token));
        var listed = new List<StoredObject>();
        await foreach (var item in storage.ListAsync("", Token))
        {
            listed.Add(item);
        }

        Assert.All([write, read, delete], ex => Assert.Equal(FileSystemCodes.LinkRefused, ex.Code));
        Assert.Empty(listed);
        Assert.False(File.Exists(Path.Combine(outside, "new.bin")));
        Assert.True(File.Exists(Path.Combine(outside, "secret.txt")));
    }

    [Fact]
    public async Task AFileLinkInsideTheRootIsNotFollowed()
    {
        var outside = Path.Combine(_temp.Path, "outside.txt");
        await File.WriteAllTextAsync(outside, "outside the root", Token);
        Directory.CreateDirectory(Path.Combine(_root, "erp"));
        if (!Platforms.TryCreateFileLink(Path.Combine(_root, "erp", "link.bin"), outside))
        {
            Assert.Skip("This account cannot create symbolic links here.");
        }

        var storage = Create();

        var read = await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync("erp/link.bin", 0, Token));
        var write = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("erp/link.bin", new MemoryStream([9]), cancellationToken: Token));

        Assert.Equal(FileSystemCodes.LinkRefused, read.Code);
        Assert.Equal(FileSystemCodes.LinkRefused, write.Code);
        Assert.Equal("outside the root", await File.ReadAllTextAsync(outside, Token));
    }

    [Fact]
    public async Task KeysThatDifferOnlyInLetterCaseAreRefused()
    {
        var storage = Create();
        await storage.PutAsync("erp/Sales/a.bin", new MemoryStream([1]), cancellationToken: Token);

        var write = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("erp/sales/b.bin", new MemoryStream([2]), cancellationToken: Token));
        var read = await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync("erp/SALES/a.bin", 0, Token));

        Assert.Equal(FileSystemCodes.CaseCollision, write.Code);
        Assert.Equal(FileSystemCodes.CaseCollision, read.Code);
        Assert.False(Directory.Exists(Path.Combine(_root, "erp", "sales")) && !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS());
    }

    [Fact]
    public async Task LongPathsWork()
    {
        var storage = Create();
        var segments = Enumerable.Range(0, 6).Select(i => new string((char)('a' + i), 90)).ToList();
        var key = string.Join('/', segments) + "/data.bin";
        var data = TestData.Bytes(5000);

        await storage.PutAsync(key, new MemoryStream(data), cancellationToken: Token);
        var stream = await storage.OpenReadAsync(key, 0, Token);
        byte[] read;
        await using (stream)
        {
            read = await TestData.ReadAllAsync(stream, Token);
        }

        Assert.True(Path.Combine(_root, key).Length > 260);
        Assert.Equal(data, read);
        Assert.True(await storage.DeleteAsync(key, Token));
    }

    [Fact]
    public async Task DeletingTheLastObjectRemovesItsEmptyFolders()
    {
        var storage = Create();
        await storage.PutAsync("erp/Sales/artifact/data.bin", new MemoryStream([1]), cancellationToken: Token);
        await storage.PutAsync("erp/Hr/artifact/data.bin", new MemoryStream([1]), cancellationToken: Token);

        await storage.DeleteAsync("erp/Sales/artifact/data.bin", Token);

        Assert.False(Directory.Exists(Path.Combine(_root, "erp", "Sales")));
        Assert.True(Directory.Exists(Path.Combine(_root, "erp", "Hr", "artifact")));
        Assert.True(Directory.Exists(_root));
    }

    [Fact]
    public async Task ReadBackVerificationReportsTheChecksumOfTheFileOnDisk()
    {
        var storage = Create(new FileSystemStorageOptions { VerifyReadBack = true });
        var data = TestData.Bytes(10_000);

        var stored = await storage.PutAsync("erp/x.bin", new MemoryStream(data), cancellationToken: Token);

        Assert.True(storage.Capabilities.ReportsChecksum);
        Assert.Equal(ContentHash.Sha256, stored.Checksum!.Algorithm);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)), stored.Checksum.Value);
        Assert.False(Create().Capabilities.ReportsChecksum);
    }

    [Fact]
    public async Task ProbeReportsFreeSpace()
    {
        var result = await Create().ProbeAsync(Token);

        Assert.True(result.Succeeded, result.ErrorCode);
        Assert.True(result.FreeBytes > 0);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task AMissingRootIsReportedAsTransientAndByTheProbe()
    {
        var storage = new FileSystemBackupStorage(
            Path.Combine(_temp.Path, "not-mounted"),
            new FileSystemStorageOptions(),
            Platforms.Current(),
            TimeProvider.System);

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("erp/x", new MemoryStream([1]), cancellationToken: Token));
        var probe = await storage.ProbeAsync(Token);

        Assert.Equal(FileSystemCodes.RootMissing, ex.Code);
        Assert.True(ex.IsTransient);
        Assert.False(probe.Succeeded);
        Assert.Equal(FileSystemCodes.RootMissing, probe.ErrorCode);
        Assert.False(Directory.Exists(Path.Combine(_temp.Path, "not-mounted")));
    }

    [Fact]
    public async Task NewFilesAndFoldersAreOwnerOnlyOnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes only.");
            return;
        }

        var storage = Create();
        await storage.PutAsync("erp/Sales/x.bin", new MemoryStream([1]), cancellationToken: Token);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_root, "erp", "Sales", "x.bin")));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.Combine(_root, "erp", "Sales")));
    }

    [Fact]
    public async Task AUncRootWorksWhenTheAdministrativeShareIsReachable()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("UNC paths are Windows only.");
        }

        var full = Path.GetFullPath(_root);
        var unc = $"\\\\localhost\\{full[0]}$\\{full[3..]}";
        if (!Directory.Exists(unc))
        {
            Assert.Skip("The administrative share of the system drive is not reachable.");
        }

        var storage = new FileSystemBackupStorage(unc, new FileSystemStorageOptions(), Platforms.Current(), TimeProvider.System);

        await storage.PutAsync("erp/unc.bin", new MemoryStream([4, 2]), cancellationToken: Token);
        var probe = await storage.ProbeAsync(Token);

        Assert.Equal([4, 2], await File.ReadAllBytesAsync(Path.Combine(_root, "erp", "unc.bin"), Token));
        Assert.True(probe.Succeeded, probe.ErrorCode);
        Assert.True(probe.FreeBytes > 0);
    }

    [Fact]
    public void ProviderValidatesItsSettings()
    {
        var provider = new FileSystemStorageProvider(Platforms.Current(), TimeProvider.System);

        Assert.Empty(provider.Validate(Target(new JsonObject { ["root"] = _root, ["verifyReadBack"] = true })));
        Assert.Equal(
            [FileSystemCodes.RootRequired],
            provider.Validate(Target([])).Select(d => d.Code));
        Assert.Equal(
            [FileSystemCodes.RootNotAbsolute],
            provider.Validate(Target(new JsonObject { ["root"] = "relative/backups" })).Select(d => d.Code));
        Assert.Equal(
            [FileSystemCodes.UnknownSetting],
            provider.Validate(Target(new JsonObject { ["root"] = _root, ["rot"] = "typo" })).Select(d => d.Code));
        Assert.Equal(
            [FileSystemCodes.SettingInvalid],
            provider.Validate(Target(new JsonObject { ["root"] = _root, ["verifyReadBack"] = "yes" })).Select(d => d.Code));
        Assert.Throws<StorageException>(() => provider.Create(Target([]), new NoSecrets()));
        Assert.Equal(FileSystemStorageProvider.ProviderKind, provider.Kind);
        Assert.Empty(provider.SecretNames);
    }

    [Fact]
    public async Task ProviderCreatesAStorageForTheConfiguredRoot()
    {
        var provider = new FileSystemStorageProvider(Platforms.Current(), TimeProvider.System);

        var storage = provider.Create(Target(new JsonObject { ["root"] = _root }), new NoSecrets());
        await using (storage)
        {
            await storage.PutAsync("erp/y.bin", new MemoryStream([7]), cancellationToken: Token);
        }

        Assert.True(File.Exists(Path.Combine(_root, "erp", "y.bin")));
    }

    [Fact]
    public async Task AShareThatRefusesPermissionChangesStillStoresTheObject()
    {
        var storage = new FileSystemBackupStorage(_root, new FileSystemStorageOptions(), new RefusingPlatform(), TimeProvider.System);

        await storage.PutAsync("erp/Sales/x.bin", new MemoryStream([5, 6]), cancellationToken: Token);
        var probe = await storage.ProbeAsync(Token);

        Assert.Equal([5, 6], await File.ReadAllBytesAsync(Path.Combine(_root, "erp", "Sales", "x.bin"), Token));
        Assert.True(probe.Reachable);
        Assert.Null(probe.FreeBytes);
    }

    private static StorageTarget Target(JsonObject settings) => new()
    {
        Id = "nas",
        Name = "NAS",
        Kind = FileSystemStorageProvider.ProviderKind,
        Settings = settings,
    };

    private sealed class RefusingPlatform : Laganor.Core.Platform.IStorageFileSystem
    {
        public long? TryGetAvailableFreeSpace(string path) => throw new IOException("not supported on this share");

        public void RestrictNewDirectory(string path) => throw new UnauthorizedAccessException("chmod refused");

        public void RestrictNewFile(string path) => throw new IOException("chmod refused");
    }

    private sealed class NoSecrets : IStorageSecretSource
    {
        public byte[]? GetBytes(string name) => null;

        public string? GetString(string name) => null;
    }
}
