using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Restore;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class ArtifactCopierTests : IDisposable
{
    private readonly StorageHarness _h = new();

    public ArtifactCopierTests()
    {
        _h.Engine.Databases.Add(FakeEngine.User("Sales"));
        _h.AddTarget("primary");
        _h.AddTarget("secondary");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    private ArtifactCopier Copier() => new(
        _h.Catalog,
        _h.Targets,
        _h.Providers,
        _h.CreateRestore(),
        _h.Encryptor,
        new UploadThrottles(new StaticOptionsMonitor<LaganorOptions>(_h.Options), _h.Time),
        _h.Paths,
        _h.Time,
        NullLogger<ArtifactCopier>.Instance)
    {
        Jitter = () => 0,
    };

    private async Task<BackupResult> BackUpThenAddArchiveAsync()
    {
        var backup = (await _h.BackUpAsync(Token)).Results.Single(r => r.Database == "Sales");
        _h.AddTarget("archive");
        return backup;
    }

    private string[] Leftovers()
        => Directory.Exists(_h.Paths.TemporaryDirectory) ? Directory.GetFiles(_h.Paths.TemporaryDirectory, ArtifactCopier.FilePrefix + "*") : [];

    private static string DataKey(BackupResult backup, string target) => backup.Copies.Single(c => c.TargetId == target).DataObjectKey!;

    [Fact]
    public async Task TheCopyIsCommittedUnderTheSameKeysAndRestoresToTheOriginalContent()
    {
        var backup = await BackUpThenAddArchiveAsync();
        var progress = new RecordingProgress<ArtifactCopyProgress>();

        var result = await Copier().CopyAsync(
            new ArtifactCopyRequest { ArtifactId = backup.ArtifactId!, ToTargetId = "archive", FromTargetId = "secondary" },
            progress,
            Token);

        Assert.Equal("secondary", result.FromTargetId);
        var copy = _h.Catalog.Copy(backup.ArtifactId!, "archive");
        Assert.Equal(CopyState.Committed, copy.State);
        Assert.Equal(DataKey(backup, "primary"), copy.DataObjectKey);
        Assert.Equal(result.CiphertextSize, _h.Bucket("archive").Get(copy.DataObjectKey!).LongLength);
        Assert.True(_h.Bucket("archive").Contains(copy.ManifestKey));
        Assert.Contains(progress.Items, p => p.Phase == ArtifactCopyPhase.Fetching && p.Bytes == p.Total && p.Total > 0);
        Assert.Contains(progress.Items, p => p.Phase == ArtifactCopyPhase.Uploading && p.Bytes == p.Total && p.Total > 0);
        Assert.Empty(Leftovers());

        var restored = await _h.CreateRestore().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = backup.ArtifactId!, PreferredTargetId = "archive" },
            null,
            Token);
        Assert.Equal("archive", restored.UsedTargetId);
        Assert.Equal(FakeEngine.ServerWritesContent + "Sales", await File.ReadAllTextAsync(restored.BackupPath, Token));
    }

    [Fact]
    public async Task ADamagedCopyIsNeverPassedOnAndAnotherCopyIsReadInstead()
    {
        var backup = await BackUpThenAddArchiveAsync();
        _h.Bucket("primary").Corrupt(DataKey(backup, "primary"), offset: BackupFileHeader.Size + 3);

        var result = await Copier().CopyAsync(
            new ArtifactCopyRequest { ArtifactId = backup.ArtifactId!, ToTargetId = "archive", FromTargetId = "primary" },
            null,
            Token);

        Assert.Equal("secondary", result.FromTargetId);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(backup.ArtifactId!, "archive").State);
    }

    [Fact]
    public async Task NothingIsWrittenWhenEveryStoredCopyIsDamaged()
    {
        var backup = await BackUpThenAddArchiveAsync();
        _h.Bucket("primary").Corrupt(DataKey(backup, "primary"), offset: BackupFileHeader.Size + 3);
        _h.Bucket("secondary").Corrupt(DataKey(backup, "secondary"), offset: BackupFileHeader.Size + 3);

        var failure = await Assert.ThrowsAsync<ArtifactCopyException>(() => Copier().CopyAsync(
            new ArtifactCopyRequest { ArtifactId = backup.ArtifactId!, ToTargetId = "archive" },
            null,
            Token));

        Assert.NotEqual(RestoreFailures.DownloadFailed, failure.Code);
        Assert.Equal(0, _h.Bucket("archive").Count);
        Assert.DoesNotContain(_h.Catalog.Copies, c => c.TargetId == "archive");
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task ATargetThatRefusesTheWriteLeavesAFailedCopyAndTheNextAttemptSucceeds()
    {
        var backup = await BackUpThenAddArchiveAsync();
        _h.Faults("archive").FailNext(
            StorageOperation.Put,
            new StorageException(StorageErrorKind.Permanent, StorageErrorCodes.AccessDenied, "The target refused the write."));
        var request = new ArtifactCopyRequest { ArtifactId = backup.ArtifactId!, ToTargetId = "archive" };

        var failure = await Assert.ThrowsAsync<ArtifactCopyException>(() => Copier().CopyAsync(request, null, Token));

        Assert.Equal(StorageErrorCodes.AccessDenied, failure.Code);
        Assert.Equal(CopyState.Failed, _h.Catalog.Copy(backup.ArtifactId!, "archive").State);
        Assert.Equal(0, _h.Bucket("archive").Count);
        Assert.Empty(Leftovers());

        await Copier().CopyAsync(request, null, Token);

        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(backup.ArtifactId!, "archive").State);
    }

    [Fact]
    public async Task ATargetThatAlreadyHoldsTheBackupOrIsSwitchedOffIsRefusedBeforeAnythingIsRead()
    {
        var backup = await BackUpThenAddArchiveAsync();
        _h.AddTarget("parked", enabled: false);
        var copier = Copier();

        var there = await Assert.ThrowsAsync<ArtifactCopyException>(() => copier.CopyAsync(
            new ArtifactCopyRequest { ArtifactId = backup.ArtifactId!, ToTargetId = "secondary" }, null, Token));
        var same = await Assert.ThrowsAsync<ArtifactCopyException>(() => copier.CopyAsync(
            new ArtifactCopyRequest { ArtifactId = backup.ArtifactId!, ToTargetId = "archive", FromTargetId = "archive" }, null, Token));
        var off = await Assert.ThrowsAsync<ArtifactCopyException>(() => copier.CopyAsync(
            new ArtifactCopyRequest { ArtifactId = backup.ArtifactId!, ToTargetId = "parked" }, null, Token));

        Assert.Equal(CopyFailures.AlreadyThere, there.Code);
        Assert.Equal(CopyFailures.SameTarget, same.Code);
        Assert.Equal(StorageErrorCodes.TargetDisabled, off.Code);
        Assert.Empty(Leftovers());
    }
}
