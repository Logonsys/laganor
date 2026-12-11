using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Restore;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Restore;

public sealed class RestoreServiceTests : IDisposable
{
    private readonly StorageHarness _h = new();
    private readonly ServerProfile _target;

    public RestoreServiceTests()
    {
        _h.Engine.Databases.AddRange([FakeEngine.User("Sales"), FakeEngine.User("Hr")]);
        _h.AddTarget("primary");
        _h.AddTarget("secondary");
        _target = new ServerProfile { Id = "test", Engine = _h.Engine.Id, StagingDirectory = Path.Combine(_h.Temp.Path, "test") };
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string RestoreDirectory => Path.Combine(_h.StagingDirectory, RestoreService.RestoreSubdirectory);

    public void Dispose() => _h.Dispose();

    private async Task<BackupResult> BackUpSalesAsync()
    {
        var report = await _h.BackUpAsync(Token);
        return report.Results.Single(r => r.Database == "Sales");
    }

    private Task<RestoreResult> RestoreAsync(BackupResult backup, string? preferred = null, IProgress<RestoreProgress>? progress = null)
        => _h.CreateRestore().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = backup.ArtifactId!, PreferredTargetId = preferred },
            progress,
            Token);

    private static string DataKey(BackupResult backup, string target) => backup.Copies.Single(c => c.TargetId == target).DataObjectKey!;

    private static string ManifestKey(BackupResult backup, string target) => backup.Copies.Single(c => c.TargetId == target).ManifestKey!;

    [Fact]
    public async Task TheArtifactIsDownloadedDecryptedVerifiedAndMatchesTheOriginal()
    {
        var backup = await BackUpSalesAsync();
        var progress = new RecordingProgress<RestoreProgress>();

        var result = await RestoreAsync(backup, "primary", progress);

        var expected = Path.Combine(RestoreDirectory, Path.GetFileName(backup.BackupPath)!);
        Assert.Equal(expected, result.BackupPath);
        Assert.Equal(FakeEngine.ServerWritesContent + "Sales", await File.ReadAllTextAsync(expected, Token));
        Assert.Equal([Path.GetFileName(expected)], Directory.GetFiles(RestoreDirectory).Select(Path.GetFileName));
        Assert.True(result.Verified);
        Assert.Equal("primary", result.UsedTargetId);
        Assert.Equal(new RestoreCopyAttempt("primary", true), Assert.Single(result.Attempts));
        Assert.Contains(progress.Items, p => p.Phase == RestorePhase.Downloading && p.TargetId == "primary" && p.Completed == p.Total && p.Total > 0);
        Assert.Contains(progress.Items, p => p.Phase == RestorePhase.Decrypting);
        Assert.Equal(RestorePhase.Done, progress.Items[^1].Phase);
    }

    [Fact]
    public async Task ACompressedBackupIsStoredAsZstdAndRestoredUnderTheEnginesFileName()
    {
        _h.Options.Backup.Compression = true;
        var backup = await BackUpSalesAsync();

        Assert.EndsWith(ContentCompression.ZstdSuffix, DataKey(backup, "primary").Replace(".enc", "", StringComparison.Ordinal), StringComparison.Ordinal);
        var part = Assert.Single((await _h.Catalog.GetArtifactAsync(backup.ArtifactId!, Token))!.Parts);
        Assert.Equal((FakeEngine.ServerWritesContent + "Sales").Length, part.DecodedSize);
        var result = await RestoreAsync(backup, "primary");

        var expected = Path.Combine(RestoreDirectory, ContentCompression.DecodedName(Path.GetFileName(backup.BackupPath)!));
        Assert.Equal(expected, result.BackupPath);
        Assert.Equal(FakeEngine.ServerWritesContent + "Sales", await File.ReadAllTextAsync(expected, Token));
        Assert.Equal([Path.GetFileName(expected)], Directory.GetFiles(RestoreDirectory).Select(Path.GetFileName));
        Assert.True(result.Verified);
    }

    [Fact]
    public async Task AnEngineThatCompressesItselfIsNotCompressedAgain()
    {
        _h.Options.Backup.Compression = true;
        _h.Engine.ReportsCompressed = true;

        var backup = await BackUpSalesAsync();

        Assert.False(ContentCompression.IsCompressed(Path.GetFileName(backup.BackupPath)!));
        Assert.Equal(FakeEngine.ServerWritesContent + "Sales", await File.ReadAllTextAsync((await RestoreAsync(backup, "primary")).BackupPath, Token));
    }

    [Fact]
    public async Task ThePreferredTargetIsUsedFirst()
    {
        var backup = await BackUpSalesAsync();

        var result = await RestoreAsync(backup, "secondary");

        Assert.Equal("secondary", result.UsedTargetId);
        Assert.Single(result.Attempts);
    }

    [Fact]
    public async Task AMissingCopyFallsBackToTheNextAndIsMarkedMissing()
    {
        var backup = await BackUpSalesAsync();
        _h.Bucket("primary").Remove(DataKey(backup, "primary"));

        var result = await RestoreAsync(backup, "primary");

        Assert.Equal("secondary", result.UsedTargetId);
        Assert.Equal(2, result.Attempts.Count);
        Assert.Equal(new RestoreCopyAttempt("primary", false, StorageErrorCodes.NotFound), result.Attempts[0] with { Detail = null });
        Assert.Equal(CopyState.Missing, _h.Catalog.Copy(backup.ArtifactId!, "primary").State);
        Assert.Equal(FakeEngine.ServerWritesContent + "Sales", await File.ReadAllTextAsync(result.BackupPath, Token));
    }

    [Fact]
    public async Task AMissingManifestFallsBackToTheNextCopy()
    {
        var backup = await BackUpSalesAsync();
        _h.Bucket("primary").Remove(ManifestKey(backup, "primary"));

        var result = await RestoreAsync(backup, "primary");

        Assert.Equal("secondary", result.UsedTargetId);
        Assert.Equal(StorageErrorCodes.NotFound, result.Attempts[0].FailureCode);
    }

    [Fact]
    public async Task ACorruptedCopyFallsBackAndLeavesNoPartialPlaintext()
    {
        var backup = await BackUpSalesAsync();
        _h.Bucket("primary").Corrupt(DataKey(backup, "primary"), offset: BackupFileHeader.Size + 3);

        var result = await RestoreAsync(backup, "primary");

        Assert.Equal("secondary", result.UsedTargetId);
        Assert.Equal(RestoreFailures.BackupCorrupted, result.Attempts[0].FailureCode);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(backup.ArtifactId!, "primary").State);
        Assert.DoesNotContain(Directory.GetFiles(RestoreDirectory), f => f.EndsWith(RestoreService.PartialSuffix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherArtifactsDataUnderTheKeyIsDetectedByTheHash()
    {
        var report = await _h.BackUpAsync(Token);
        var sales = report.Results.Single(r => r.Database == "Sales");
        var hr = report.Results.Single(r => r.Database == "Hr");
        var primary = _h.Bucket("primary");
        primary.Set(DataKey(sales, "primary"), primary.Get(DataKey(hr, "primary")), _h.Time.GetUtcNow());

        var result = await RestoreAsync(sales, "primary");

        Assert.Equal(RestoreFailures.HashMismatch, result.Attempts[0].FailureCode);
        Assert.Equal("secondary", result.UsedTargetId);
    }

    [Fact]
    public async Task WhenEveryCopyFailsTheRestoreFailsWithEveryAttempt()
    {
        var backup = await BackUpSalesAsync();
        _h.Bucket("primary").Remove(DataKey(backup, "primary"));
        _h.Bucket("secondary").Corrupt(DataKey(backup, "secondary"), offset: BackupFileHeader.Size + 10);

        var ex = await Assert.ThrowsAsync<RestoreException>(() => RestoreAsync(backup, "primary"));

        Assert.Equal(RestoreFailures.BackupCorrupted, ex.Failure);
        Assert.Equal(["primary", "secondary"], ex.Attempts.Select(a => a.TargetId));
        Assert.All(ex.Attempts, a => Assert.False(a.Succeeded));
        Assert.False(Directory.Exists(RestoreDirectory) && Directory.EnumerateFiles(RestoreDirectory).Any());
    }

    [Fact]
    public async Task ATruncatedCopyIsRejected()
    {
        _h.Targets.Targets.RemoveAll(t => t.Id == "secondary");
        var backup = await BackUpSalesAsync();
        var key = DataKey(backup, "primary");
        var data = _h.Bucket("primary").Get(key);
        _h.Bucket("primary").Set(key, data[..BackupFileHeader.Size], _h.Time.GetUtcNow());

        var ex = await Assert.ThrowsAsync<RestoreException>(() => RestoreAsync(backup));

        Assert.Equal(RestoreFailures.BackupTruncated, ex.Failure);
    }

    [Fact]
    public async Task ATransientReadFailureIsRetriedOnTheSameCopy()
    {
        var backup = await BackUpSalesAsync();
        _h.Faults("primary").FailNext(StorageOperation.OpenRead, StorageFaults.Transient(), times: 2);

        var result = await RestoreAsync(backup, "primary");

        Assert.Equal("primary", result.UsedTargetId);
        Assert.Single(result.Attempts);
    }

    [Fact]
    public async Task ADeletedTargetFallsBackToTheNextCopy()
    {
        var backup = await BackUpSalesAsync();
        _h.Targets.Targets.RemoveAll(t => t.Id == "primary");

        var result = await RestoreAsync(backup, "primary");

        Assert.Equal("secondary", result.UsedTargetId);
        Assert.Equal(StorageErrorCodes.TargetNotFound, result.Attempts[0].FailureCode);
    }

    [Fact]
    public async Task AKeyringWithoutTheKeyFailsWithUnknownKey()
    {
        var backup = await BackUpSalesAsync();
        var otherKeyring = new Keyring(new InMemorySecretStore(), _h.Time);
        otherKeyring.CreateFirstKey();
        var encryptor = new BackupEncryptor(otherKeyring, new StaticOptionsMonitor<LaganorOptions>(_h.Options));

        var ex = await Assert.ThrowsAsync<RestoreException>(() => _h.CreateRestore(encryptor: encryptor).RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = backup.ArtifactId!, Verify = false },
            cancellationToken: Token));

        Assert.Equal(RestoreFailures.DecryptionUnknownKey, ex.Failure);
    }

    [Fact]
    public async Task ABackupMadeBeforeAKeyRotationRestoresAfterIt()
    {
        var backup = await BackUpSalesAsync();
        _h.Keyring.Rotate();

        var result = await RestoreAsync(backup);

        Assert.Equal(FakeEngine.ServerWritesContent + "Sales", await File.ReadAllTextAsync(result.BackupPath, Token));
    }

    [Fact]
    public async Task AnUnencryptedArtifactIsRestoredWithoutDecrypting()
    {
        _h.Options.Encryption.Enabled = false;
        var backup = await BackUpSalesAsync();
        var output = Path.Combine(_h.Temp.Path, "out", "sales.bak");

        var result = await _h.CreateRestore().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = backup.ArtifactId!, OutputPath = output, Verify = false },
            cancellationToken: Token);

        Assert.Equal(output, result.BackupPath);
        Assert.Equal(FakeEngine.ServerWritesContent + "Sales", await File.ReadAllTextAsync(output, Token));
        Assert.Equal(VerificationOutcome.NotRequested, result.Verification);
    }

    [Fact]
    public async Task AnUnencryptedManifestIsRefusedForAnEncryptedArtifact()
    {
        _h.Targets.Targets.RemoveAll(t => t.Id == "secondary");
        var backup = await BackUpSalesAsync();
        var manifestKey = ManifestKey(backup, "primary");
        var plain = await _h.Encryptor.DecryptBytesAsync(_h.Bucket("primary").Get(manifestKey), Token);
        _h.Bucket("primary").Set(manifestKey, plain, _h.Time.GetUtcNow());

        var ex = await Assert.ThrowsAsync<RestoreException>(() => RestoreAsync(backup));

        Assert.Equal(ManifestErrors.Unencrypted, ex.Failure);
    }

    [Fact]
    public async Task AnUnknownArtifactIsATypedFailure()
    {
        var ex = await Assert.ThrowsAsync<RestoreException>(() => _h.CreateRestore().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = "20260101T000000000Z-00000000" },
            cancellationToken: Token));

        Assert.Equal(RestoreFailures.ArtifactNotFound, ex.Failure);
    }

    [Fact]
    public async Task AnArtifactWithoutACommittedCopyIsATypedFailure()
    {
        _h.Faults("primary").FailAlways(StorageOperation.Put, _ => StorageFaults.Permanent());
        _h.Faults("secondary").FailAlways(StorageOperation.Put, _ => StorageFaults.Permanent());
        var backup = await BackUpSalesAsync();

        var ex = await Assert.ThrowsAsync<RestoreException>(() => RestoreAsync(backup));

        Assert.Equal(RestoreFailures.NoCopyAvailable, ex.Failure);
    }

    [Fact]
    public async Task RestoreToANewDatabaseUsesTheTargetServerStaging()
    {
        var backup = await BackUpSalesAsync();

        var result = await _h.CreateRestore().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = backup.ArtifactId!, RestoreTarget = _target, NewDatabaseName = "Sales_Copy" },
            cancellationToken: Token);

        Assert.Equal("Sales_Copy", result.RestoredDatabase);
        Assert.StartsWith(_target.StagingDirectory!, result.BackupPath, StringComparison.Ordinal);
        var (path, database) = Assert.Single(_h.Engine.Restored);
        Assert.Equal(result.BackupPath, path);
        Assert.Equal("Sales_Copy", database);
    }

    [Fact]
    public async Task VerificationFailureBlocksTheRestore()
    {
        var backup = await BackUpSalesAsync();
        _h.Engine.VerifyFailure = new InvalidOperationException("bad media");

        var ex = await Assert.ThrowsAsync<RestoreException>(() => _h.CreateRestore().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = backup.ArtifactId!, RestoreTarget = _target, NewDatabaseName = "x" },
            cancellationToken: Token));

        Assert.Equal(RestoreFailures.VerificationFailed, ex.Failure);
        Assert.Empty(_h.Engine.Restored);
    }

    [Fact]
    public async Task VerificationFailureWithoutRestoreIsReported()
    {
        var backup = await BackUpSalesAsync();
        _h.Engine.VerifyFailure = new InvalidOperationException("bad media");

        var result = await RestoreAsync(backup);

        Assert.Equal(VerificationOutcome.Failed, result.Verification);
        Assert.Equal("bad media", result.VerifyErrorDetail);
    }

    [Fact]
    public async Task AnEngineRestoreFailureIsWrappedOrKept()
    {
        var backup = await BackUpSalesAsync();
        _h.Engine.RestoreFailure = new InvalidOperationException("disk full");

        var wrapped = await Assert.ThrowsAsync<RestoreException>(() => _h.CreateRestore().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = backup.ArtifactId!, RestoreTarget = _target, NewDatabaseName = "x" },
            cancellationToken: Token));
        _h.Engine.RestoreFailure = new RestoreException(RestoreFailures.TargetDatabaseExists, "exists");
        var kept = await Assert.ThrowsAsync<RestoreException>(() => _h.CreateRestore().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = backup.ArtifactId!, RestoreTarget = _target, NewDatabaseName = "x" },
            cancellationToken: Token));

        Assert.Equal(RestoreFailures.RestoreFailed, wrapped.Failure);
        Assert.Equal(RestoreFailures.TargetDatabaseExists, kept.Failure);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "name")]
    public async Task InconsistentRestoreTargetAndNameAreRejected(bool withTarget, string? newName)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _h.CreateRestore().RestoreAsync(
            new RestoreRequest
            {
                SourceServer = _h.Server,
                ArtifactId = "20260101T000000000Z-00000000",
                RestoreTarget = withTarget ? _target : null,
                NewDatabaseName = newName,
            },
            cancellationToken: Token));
    }

    [Fact]
    public async Task TheRestoredFileNameComesFromTheCatalogAndCannotEscape()
    {
        var backup = await BackUpSalesAsync();
        var artifact = await _h.Catalog.GetArtifactAsync(backup.ArtifactId!, Token);
        await _h.Catalog.UpsertArtifactAsync(artifact! with { Parts = [artifact.Parts[0] with { Name = "../../escape.bak" }] }, Token);

        var ex = await Assert.ThrowsAsync<RestoreException>(() => RestoreAsync(backup));

        Assert.Equal(ManifestErrors.Mismatch, ex.Failure);
        Assert.False(File.Exists(Path.Combine(_h.Temp.Path, "escape.bak")));
        Assert.False(File.Exists(Path.Combine(_h.StagingDirectory, "escape.bak")));
    }
}
