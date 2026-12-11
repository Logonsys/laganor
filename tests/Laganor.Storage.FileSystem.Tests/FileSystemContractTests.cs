using Laganor.Core.Storage;
using Laganor.Storage.Contract;

namespace Laganor.Storage.FileSystem.Tests;

public sealed class FileSystemContractTests : StorageContractTests
{
    private readonly TempRoot _root = new();

    protected override Task<IBackupStorage> CreateStorageAsync()
        => Task.FromResult<IBackupStorage>(new FileSystemBackupStorage(
            _root.Path,
            new FileSystemStorageOptions(),
            Platforms.Current(),
            TimeProvider.System));

    protected override Task DisposeStorageAsync()
    {
        _root.Dispose();
        return Task.CompletedTask;
    }
}

public sealed class FileSystemReadBackContractTests : StorageContractTests
{
    private readonly TempRoot _root = new();

    protected override int LargeObjectSize => 3 * 1024 * 1024;

    protected override Task<IBackupStorage> CreateStorageAsync()
        => Task.FromResult<IBackupStorage>(new FileSystemBackupStorage(
            _root.Path,
            new FileSystemStorageOptions { VerifyReadBack = true, BufferSize = 4096 },
            Platforms.Current(),
            TimeProvider.System));

    protected override Task DisposeStorageAsync()
    {
        _root.Dispose();
        return Task.CompletedTask;
    }
}
