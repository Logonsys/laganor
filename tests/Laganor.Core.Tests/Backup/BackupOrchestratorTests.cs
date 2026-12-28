using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Auditing;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Notifications;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class BackupOrchestratorTests : IDisposable
{
    private readonly StorageHarness _h = new();

    public BackupOrchestratorTests()
    {
        _h.Engine.Databases.AddRange([FakeEngine.User("Sales"), FakeEngine.User("Hr")]);
        _h.AddTarget("primary");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task ADatabaseTheEngineSaysToSkipIsSkippedWithItsReasonAndTheRunStillSucceeds()
    {
        _h.Engine.Databases.RemoveAll(d => d.Name == "Hr");
        _h.Engine.Databases.Add(FakeEngine.User("Hr") with { SkipCode = "fake.elsewhere" });
        var progress = new RecordingProgress<BackupProgress>();

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, progress: progress, cancellationToken: Token);

        Assert.False(report.AnyFailed);
        Assert.False(report.NothingStored);
        Assert.Equal(1, report.SuccessCount);
        Assert.Equal(1, report.SkippedCount);
        var hr = report.Results.Single(r => r.Database == "Hr");
        Assert.Equal(BackupStatus.Skipped, hr.Status);
        Assert.Equal("fake.elsewhere", hr.ErrorCode);
        Assert.Null(hr.ArtifactId);
        Assert.Equal(["Sales"], _h.Engine.BackedUp);
        Assert.Contains(progress.Items, p => p.Code == BackupProgressCode.DatabaseSkipped && p.Database == "Hr");
        Assert.Equal(BackupProgressCode.Completed, progress.Items[^1].Code);
    }

    [Fact]
    public async Task ARunWhereEveryDatabaseIsSkippedIsNotAFailure()
    {
        _h.Engine.Databases.Clear();
        _h.Engine.Databases.AddRange([FakeEngine.User("Sales") with { SkipCode = "fake.elsewhere" }, FakeEngine.User("Hr") with { SkipCode = "fake.elsewhere" }]);

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, cancellationToken: Token);

        Assert.Null(report.Failure);
        Assert.False(report.AnyFailed);
        Assert.False(report.NothingStored);
        Assert.Equal(2, report.SkippedCount);
        Assert.Empty(_h.Engine.BackedUp);
        Assert.Equal(0, _h.Bucket("primary").Count);
    }

    [Fact]
    public async Task SuccessfulRunStoresEncryptedDataAndAManifestPerDatabaseAndRecordsTheCatalog()
    {
        var progress = new RecordingProgress<BackupProgress>();

        var report = await _h.CreateOrchestrator().RunAsync(
            _h.Server, progress: progress, trigger: RunTrigger.Scheduled, cancellationToken: Token);

        Assert.Null(report.Failure);
        Assert.False(report.AnyFailed);
        Assert.Equal(RunTrigger.Scheduled, report.Trigger);
        Assert.Equal(["Hr", "Sales"], report.Results.Select(r => r.Database));
        var bucket = _h.Bucket("primary");
        Assert.Equal(4, bucket.Count);
        foreach (var result in report.Results)
        {
            Assert.Equal(BackupStatus.Success, result.Status);
            Assert.NotNull(result.ArtifactId);
            Assert.Null(result.EncryptedPath);
            Assert.False(File.Exists(result.BackupPath));
            var copy = Assert.Single(result.Copies);
            Assert.Equal(BackupCopyStatus.Committed, copy.Status);
            Assert.Equal(1, copy.Attempts);
            Assert.StartsWith($"erp/{result.Database}/{result.ArtifactId}/", copy.DataObjectKey, StringComparison.Ordinal);
            Assert.EndsWith("Z" + result.ArtifactId![^9..] + ".bak.enc", copy.DataObjectKey, StringComparison.Ordinal);
            Assert.Equal($"erp/{result.Database}/{result.ArtifactId}/{ArtifactKeys.EncryptedManifestName}", copy.ManifestKey);
            var stored = bucket.Get(copy.DataObjectKey!);
            Assert.Equal("LGNR"u8.ToArray(), stored[..4]);
            Assert.DoesNotContain(FakeEngine.ServerWritesContent, Encoding.UTF8.GetString(stored), StringComparison.Ordinal);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(stored)), copy.CiphertextSha256);
            Assert.Equal(stored.Length, copy.CiphertextSize);
            Assert.Equal("LGNR"u8.ToArray(), bucket.Get(copy.ManifestKey!)[..4]);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FakeEngine.ServerWritesContent + result.Database))), result.PlainSha256);
            Assert.Equal($"primary:{copy.DataObjectKey}", result.StorageObjectId);
        }

        Assert.Equal(2, _h.Catalog.Artifacts.Count);
        Assert.All(_h.Catalog.Copies, c => Assert.Equal(CopyState.Committed, c.State));
        Assert.Equal(2, _h.Engine.Verified.Count);
        Assert.Equal(1, _h.Retention.Calls);
        Assert.Same(report, Assert.Single(_h.Notifier.Sent));
        Assert.Same(report, Assert.Single(_h.History.Reports));
        Assert.Empty(Directory.GetFiles(_h.StagingDirectory));

        var items = progress.Items;
        Assert.Equal(BackupPhase.Discovering, items[0].Phase);
        Assert.Contains(items, p => p.Phase == BackupPhase.Uploading && p.TargetId == "primary" && p.Percent == 100
            && p.TransferredBytes == p.SizeBytes);
        Assert.Contains(items, p => p.Phase == BackupPhase.Retention);
        Assert.Equal(BackupProgressCode.Completed, items[^1].Code);
    }

    [Fact]
    public async Task TheManifestIsWrittenLastAndDescribesTheCopy()
    {
        var order = new List<string>();
        _h.Faults("primary").InspectPut = (key, _) =>
        {
            lock (order)
            {
                order.Add(key);
            }

            return null;
        };

        var report = await _h.BackUpAsync(Token);

        Assert.All(report.Results, r =>
        {
            var copy = Assert.Single(r.Copies);
            Assert.True(order.IndexOf(copy.DataObjectKey!) < order.IndexOf(copy.ManifestKey!));
        });
        var sales = report.Results.Single(r => r.Database == "Sales");
        var manifest = ManifestSerializer.Parse(await _h.Encryptor.DecryptBytesAsync(_h.Bucket("primary").Get(sales.Copies[0].ManifestKey!), Token));
        Assert.Equal(sales.ArtifactId, manifest.ArtifactId);
        Assert.Equal("erp", manifest.SourceId);
        Assert.Equal(FakeEngine.ServerWritesId, manifest.EngineId);
        Assert.Equal("Sales", manifest.Unit);
        Assert.Equal("primary", manifest.TargetId);
        Assert.Equal(sales.PlainSha256, manifest.PlaintextSha256);
        Assert.Equal(sales.Copies[0].CiphertextSha256, manifest.CiphertextSha256);
        Assert.Equal(sales.Copies[0].DataObjectKey, manifest.DataObjectKey);
        Assert.Equal(_h.Keyring.List()[0].Id.ToString(), manifest.Encryption!.KeyId);
        Assert.Equal(BackupCipher.MinChunkSize, manifest.Encryption.ChunkSize);
        Assert.Equal(ProductInfo.Version, manifest.ProductVersion);
        Assert.Null(manifest.MethodId);
        Assert.Null(manifest.ParentArtifactId);
        Assert.Single(manifest.Parts);
    }

    [Fact]
    public async Task TwoTargetsReceiveIndependentlyEncryptedCopiesOfTheSameArtifact()
    {
        _h.AddTarget("secondary");

        var report = await _h.BackUpAsync(Token);

        Assert.False(report.AnyFailed);
        foreach (var result in report.Results)
        {
            Assert.Equal(["primary", "secondary"], result.Copies.Select(c => c.TargetId).Order(StringComparer.Ordinal));
            var first = _h.Bucket("primary").Get(result.Copies.Single(c => c.TargetId == "primary").DataObjectKey!);
            var second = _h.Bucket("secondary").Get(result.Copies.Single(c => c.TargetId == "secondary").DataObjectKey!);
            Assert.Equal(first.Length, second.Length);
            Assert.NotEqual(first[..BackupFileHeader.Size], second[..BackupFileHeader.Size]);
            Assert.NotEqual(result.Copies[0].CiphertextSha256, result.Copies[1].CiphertextSha256);
            var copies = _h.Catalog.Copies.Where(c => c.ArtifactId == result.ArtifactId).ToList();
            Assert.Equal(2, copies.Count);
            Assert.All(copies, c => Assert.Equal(CopyState.Committed, c.State));
        }
    }

    [Fact]
    public async Task OneFailingTargetDoesNotAffectTheOtherAndMarksTheDatabaseAsPartlyStored()
    {
        _h.AddTarget("secondary");
        _h.Faults("secondary").FailAlways(StorageOperation.Put, _ => StorageFaults.Permanent());

        var report = await _h.BackUpAsync(Token);

        Assert.True(report.AnyFailed);
        Assert.False(report.NothingStored);
        Assert.Equal(2, report.PartialCount);
        Assert.Equal(0, report.FailedCount);
        Assert.All(report.Results, r =>
        {
            Assert.Equal(BackupStatus.Partial, r.Status);
            Assert.Equal(BackupPhase.Uploading, r.FailedPhase);
            Assert.Equal(BackupErrorCodes.CopyFailed, r.ErrorCode);
            Assert.Equal(BackupCopyStatus.Committed, r.Copies.Single(c => c.TargetId == "primary").Status);
            var failed = r.Copies.Single(c => c.TargetId == "secondary");
            Assert.Equal(BackupCopyStatus.Failed, failed.Status);
            Assert.Equal(StorageErrorCodes.AccessDenied, failed.ErrorCode);
            Assert.Equal(1, failed.Attempts);
            Assert.Equal(CopyState.Failed, _h.Catalog.Copy(r.ArtifactId!, "secondary").State);
            Assert.Equal(CopyState.Committed, _h.Catalog.Copy(r.ArtifactId!, "primary").State);
        });
        Assert.Equal(4, _h.Bucket("primary").Count);
        Assert.Equal(0, _h.Bucket("secondary").Count);
        Assert.Empty(Directory.GetFiles(_h.StagingDirectory));
    }

    [Fact]
    public async Task ASlowTargetDoesNotHoldBackTheOther()
    {
        _h.Engine.Databases.RemoveAll(d => d.Name == "Hr");
        _h.AddTarget("slow");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Faults("primary").InspectPut = (key, _) =>
        {
            if (key.EndsWith(ArtifactKeys.EncryptedManifestName, StringComparison.Ordinal))
            {
                fastCommitted.TrySetResult();
            }

            return null;
        };
        _h.Faults("slow").BeforePut = (_, token) => release.Task.WaitAsync(token);

        var run = _h.BackUpAsync(Token);
        await fastCommitted.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (_h.Bucket("primary").Count < 2 && waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(10, Token);
        }

        Assert.False(run.IsCompleted);
        Assert.Equal(2, _h.Bucket("primary").Count);
        Assert.Equal(0, _h.Bucket("slow").Count);
        release.SetResult();
        var report = await run;
        Assert.False(report.AnyFailed);
        Assert.Equal(2, _h.Bucket("slow").Count);
    }

    [Fact]
    public async Task TransientFailuresAreRetriedAndEveryAttemptUsesAFreshHeader()
    {
        _h.Engine.Databases.RemoveAll(d => d.Name == "Hr");
        var headers = new List<byte[]>();
        _h.Faults("primary").InspectPut = (key, data) =>
        {
            if (key.EndsWith(".bak.enc", StringComparison.Ordinal))
            {
                headers.Add(data[..BackupFileHeader.Size]);
                if (headers.Count < 3)
                {
                    return StorageFaults.Transient();
                }
            }

            return null;
        };

        var report = await _h.BackUpAsync(Token);

        var copy = Assert.Single(Assert.Single(report.Results).Copies);
        Assert.Equal(BackupCopyStatus.Committed, copy.Status);
        Assert.Equal(3, copy.Attempts);
        Assert.Equal(3, headers.Count);
        Assert.Equal(3, headers.Select(Convert.ToHexString).Distinct().Count());
    }

    [Fact]
    public async Task ExhaustedRetriesFailTheCopyAndRemoveTheStagingFile()
    {
        _h.Faults("primary").FailAlways(StorageOperation.Put, _ => StorageFaults.Transient());

        var report = await _h.BackUpAsync(Token);

        Assert.All(report.Results, r =>
        {
            var copy = Assert.Single(r.Copies);
            Assert.Equal(BackupCopyStatus.Failed, copy.Status);
            Assert.Equal(StorageErrorCodes.Unavailable, copy.ErrorCode);
            Assert.Equal(3, copy.Attempts);
        });
        Assert.Equal(6, _h.Faults("primary").PutCalls);
        Assert.Empty(Directory.GetFiles(_h.StagingDirectory));
    }

    [Fact]
    public async Task ASizeMismatchReportedByTheStorageIsRetried()
    {
        _h.Engine.Databases.RemoveAll(d => d.Name == "Hr");
        var calls = 0;
        _h.Faults("primary").MisreportPut = stored => Interlocked.Increment(ref calls) == 1 ? stored with { SizeBytes = stored.SizeBytes - 1 } : stored;

        var report = await _h.BackUpAsync(Token);

        Assert.Equal(2, Assert.Single(Assert.Single(report.Results).Copies).Attempts);
    }

    [Fact]
    public async Task AChecksumMismatchReportedByTheStorageIsRetried()
    {
        _h.Engine.Databases.RemoveAll(d => d.Name == "Hr");
        var calls = 0;
        _h.Faults("primary").MisreportPut = stored => stored.Key.EndsWith(".bak.enc", StringComparison.Ordinal) && Interlocked.Increment(ref calls) == 1
            ? stored with { Checksum = new ContentHash(ContentHash.Sha256, new string('0', 64)) }
            : stored;

        var report = await _h.BackUpAsync(Token);

        Assert.Equal(2, Assert.Single(Assert.Single(report.Results).Copies).Attempts);
    }

    [Fact]
    public async Task AFailedManifestRemovesTheUncommittedDataObject()
    {
        _h.Faults("primary").InspectPut = (key, _) =>
            key.EndsWith(ArtifactKeys.EncryptedManifestName, StringComparison.Ordinal) ? StorageFaults.Permanent() : null;

        var report = await _h.BackUpAsync(Token);

        Assert.All(report.Results, r => Assert.Equal(BackupCopyStatus.Failed, Assert.Single(r.Copies).Status));
        Assert.Equal(0, _h.Bucket("primary").Count);
    }

    [Fact]
    public async Task EncryptionDisabledStoresPlainDataAndAPlainManifest()
    {
        _h.Options.Encryption.Enabled = false;
        _h.Options.Backup.VerifyAfterBackup = false;

        var report = await _h.BackUpAsync(Token);

        Assert.Empty(_h.Engine.Verified);
        Assert.All(report.Results, r =>
        {
            Assert.Equal(BackupStatus.Success, r.Status);
            var copy = Assert.Single(r.Copies);
            Assert.EndsWith("Z" + r.ArtifactId![^9..] + ".bak", copy.DataObjectKey, StringComparison.Ordinal);
            Assert.EndsWith(ArtifactKeys.PlainManifestName, copy.ManifestKey, StringComparison.Ordinal);
            Assert.Equal(FakeEngine.ServerWritesContent + r.Database, Encoding.UTF8.GetString(_h.Bucket("primary").Get(copy.DataObjectKey!)));
            Assert.Null(ManifestSerializer.Parse(_h.Bucket("primary").Get(copy.ManifestKey!)).Encryption);
        });
        Assert.Empty(Directory.GetFiles(_h.StagingDirectory));
    }

    [Fact]
    public async Task NoUsableTargetRefusesTheRunBeforeTheEngineIsAsked()
    {
        _h.Targets.Targets.Clear();
        var progress = new RecordingProgress<BackupProgress>();

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, progress: progress, cancellationToken: Token);

        Assert.Equal(BackupRunFailure.NoStorageTarget, report.Failure);
        Assert.StartsWith(BackupErrorCodes.NoStorageTarget, report.FailureDetail, StringComparison.Ordinal);
        Assert.Empty(report.Results);
        Assert.Empty(_h.Engine.Requests);
        Assert.Same(report, Assert.Single(_h.History.Reports));
        Assert.Same(report, Assert.Single(_h.Notifier.Sent));
        Assert.Equal(0, _h.Retention.Calls);
        Assert.Equal(BackupProgressCode.NoStorageTarget, progress.Items[^1].Code);
        var audit = Assert.Single(_h.Audit.Events);
        Assert.Equal(AuditActions.BackupRefused, audit.Action);
        Assert.False(audit.Succeeded);
        Assert.Equal("erp", audit.TargetId);
        Assert.Equal(BackupErrorCodes.NoStorageTarget, audit.Detail["code"]);
    }

    [Fact]
    public async Task ListedTargetsThatAreMissingDisabledOrInvalidAreNotUsed()
    {
        _h.AddTarget("off", enabled: false);
        var broken = _h.AddTarget("broken");
        broken.Settings.Remove(InMemoryStorageProvider.BucketSetting);
        _h.Server.StorageTargets = ["ghost", "off", "broken"];

        var report = await _h.BackUpAsync(Token);

        Assert.Equal(BackupRunFailure.NoStorageTarget, report.Failure);
        Assert.Contains("ghost (storage.target-not-found)", report.FailureDetail, StringComparison.Ordinal);
        Assert.Contains("off (storage.target-disabled)", report.FailureDetail, StringComparison.Ordinal);
        Assert.Contains("broken (memory.bucket-required)", report.FailureDetail, StringComparison.Ordinal);
        Assert.Empty(_h.Engine.Requests);
    }

    [Fact]
    public async Task ASourceWritesOnlyToItsListedTargets()
    {
        _h.AddTarget("secondary");
        _h.Server.StorageTargets = ["secondary"];

        var report = await _h.BackUpAsync(Token);

        Assert.All(report.Results, r => Assert.Equal("secondary", Assert.Single(r.Copies).TargetId));
        Assert.Equal(0, _h.Bucket("primary").Count);
    }

    [Fact]
    public async Task AnEmptyTargetListUsesEveryEnabledTarget()
    {
        _h.AddTarget("secondary");
        _h.AddTarget("off", enabled: false);

        var report = await _h.BackUpAsync(Token);

        Assert.All(report.Results, r => Assert.Equal(["primary", "secondary"], r.Copies.Select(c => c.TargetId).Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task UnreadableTargetsRefuseTheRun()
    {
        _h.Targets.Failure = new InvalidOperationException("database busy");

        var report = await _h.BackUpAsync(Token);

        Assert.Equal(BackupRunFailure.NoStorageTarget, report.Failure);
        Assert.Empty(_h.Engine.Requests);
    }

    [Fact]
    public async Task AMissingSecretFailsOnlyThatCopy()
    {
        var locked = _h.AddTarget("locked");
        locked.Settings[InMemoryStorageProvider.RequireSecretSetting] = true;

        var report = await _h.BackUpAsync(Token);

        Assert.All(report.Results, r =>
        {
            Assert.Equal(StorageErrorCodes.SecretMissing, r.Copies.Single(c => c.TargetId == "locked").ErrorCode);
            Assert.Equal(BackupCopyStatus.Committed, r.Copies.Single(c => c.TargetId == "primary").Status);
        });
    }

    [Fact]
    public async Task TheTargetSecretIsReadFromTheVaultUnderItsPerTargetName()
    {
        var locked = _h.AddTarget("locked");
        locked.Settings[InMemoryStorageProvider.RequireSecretSetting] = true;
        _h.Secrets.SetString(StorageSecretNames.For("locked", InMemoryStorageProvider.AccessSecretName), "s3cr3t");

        var report = await _h.BackUpAsync(Token);

        Assert.False(report.AnyFailed);
        Assert.All(report.Results, r => Assert.Equal(2, r.Copies.Count));
        Assert.Equal("storage-locked-access-secret", StorageSecretNames.For("locked", InMemoryStorageProvider.AccessSecretName));
    }

    [Fact]
    public async Task StorageInstancesAreDisposedAtTheEndOfTheRun()
    {
        await _h.BackUpAsync(Token);

        Assert.Equal(1, _h.Memory.Created);
        Assert.All(_h.Memory.Instances, i => Assert.True(i.Disposed));
    }

    [Fact]
    public async Task FailedDatabaseIsRecordedAndTheRunContinues()
    {
        _h.Engine.Databases.Add(FakeEngine.User("Stock"));
        _h.Engine.FailBackupFor.Add("Sales");
        _h.Engine.FailVerifyFor.Add("Stock");
        var progress = new RecordingProgress<BackupProgress>();

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, progress: progress, cancellationToken: Token);

        Assert.True(report.AnyFailed);
        Assert.Equal(1, report.SuccessCount);
        Assert.Equal(2, report.FailedCount);
        var sales = report.Results.Single(r => r.Database == "Sales");
        Assert.Equal(BackupPhase.BackingUp, sales.FailedPhase);
        Assert.Equal("backup of Sales failed", sales.ErrorDetail);
        Assert.Equal(BackupPhase.Verifying, report.Results.Single(r => r.Database == "Stock").FailedPhase);
        Assert.Equal(1, _h.Retention.Calls);
        Assert.Same(report, Assert.Single(_h.Notifier.Sent));
        Assert.Contains(progress.Items, p => p.Phase == BackupPhase.Failed && p.Database == "Sales" && p.Code == BackupProgressCode.DatabaseFailed);
        Assert.Equal(BackupProgressCode.CompletedWithErrors, progress.Items[^1].Code);
        Assert.Empty(Directory.GetFiles(_h.StagingDirectory));
    }

    [Fact]
    public async Task CancellationMidRunStopsWithoutRetentionOrNotification()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _h.Engine.OnBackup = (database, _) =>
        {
            if (database == "Sales")
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        };
        var progress = new RecordingProgress<BackupProgress>();

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, progress: progress, cancellationToken: cts.Token);

        Assert.True(report.Cancelled);
        Assert.Equal("Hr", Assert.Single(report.Results).Database);
        Assert.Equal(0, _h.Retention.Calls);
        Assert.Empty(_h.Notifier.Sent);
        Assert.Same(report, Assert.Single(_h.History.Reports));
        Assert.Equal(BackupProgressCode.Cancelled, progress.Items[^1].Code);
    }

    [Fact]
    public async Task CancellationDuringUploadLeavesNoObjectAndNoStagingFile()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _h.Faults("primary").DuringPut = (_, _, _) =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, cancellationToken: cts.Token);

        Assert.True(report.Cancelled);
        Assert.Empty(report.Results);
        Assert.Empty(Directory.GetFiles(_h.StagingDirectory));
        Assert.Equal(0, _h.Bucket("primary").Count);
        var copy = Assert.Single(_h.Catalog.Copies);
        Assert.Equal(CopyState.Failed, copy.State);
        Assert.Equal(BackupErrorCodes.Cancelled, copy.ErrorCode);
    }

    [Fact]
    public async Task MissingActiveKeyFailsEachDatabaseWithACodeBeforeUploading()
    {
        var emptyKeyring = new Keyring(new InMemorySecretStore(), _h.Time);
        var encryptor = new BackupEncryptor(emptyKeyring, new StaticOptionsMonitor<LaganorOptions>(_h.Options));

        var report = await _h.CreateOrchestrator(encryptor: encryptor).RunAsync(_h.Server, cancellationToken: Token);

        Assert.All(report.Results, r =>
        {
            Assert.Equal(BackupStatus.Failed, r.Status);
            Assert.Equal(BackupPhase.Encrypting, r.FailedPhase);
            Assert.Equal(BackupEncryptionErrors.NoActiveKey, r.ErrorCode);
        });
        Assert.Equal(0, _h.Bucket("primary").Count);
        Assert.Empty(_h.Engine.Requests);
        Assert.False(Directory.Exists(_h.StagingDirectory));
    }

    [Fact]
    public async Task CancellationDuringDiscoveryIsRecordedAsCancelled()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _h.Engine.BeforeList = token =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, cancellationToken: cts.Token);

        Assert.True(report.Cancelled);
        Assert.Null(report.Failure);
        Assert.Single(_h.History.Reports);
    }

    [Fact]
    public async Task ConnectionFailureEndsRunWithFailureCodeAndNotifies()
    {
        _h.Engine.ListFailure = new InvalidOperationException("Login failed for user 'backup'.");
        var progress = new RecordingProgress<BackupProgress>();

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, progress: progress, cancellationToken: Token);

        Assert.Equal(BackupRunFailure.ConnectionFailed, report.Failure);
        Assert.Equal("Login failed for user 'backup'.", report.FailureDetail);
        Assert.Empty(report.Results);
        Assert.Equal(0, _h.Retention.Calls);
        Assert.Same(report, Assert.Single(_h.Notifier.Sent));
        Assert.Equal(BackupProgressCode.ConnectionFailed, progress.Items[^1].Code);
    }

    [Fact]
    public async Task ASecretThatCannotBeReadIsNamedAsTheCauseInsteadOfTheConnection()
    {
        _h.Engine.ListFailure = new SecretVaultException("secrets.source-unreachable", "The secret 'db-password-erp' comes from the external source 'corporate-vault' and is not available (secrets.source-unreachable).");
        var progress = new RecordingProgress<BackupProgress>();

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, progress: progress, cancellationToken: Token);

        Assert.Equal(BackupRunFailure.SecretUnavailable, report.Failure);
        Assert.Contains("secrets.source-unreachable", report.FailureDetail, StringComparison.Ordinal);
        Assert.Empty(report.Results);
        Assert.Same(report, Assert.Single(_h.Notifier.Sent));
        Assert.Equal(BackupProgressCode.SecretUnavailable, progress.Items[^1].Code);
        Assert.Equal(BackupErrorCodes.SecretUnavailable, BackupRunEvents.CodeOf(report.Failure));
    }

    [Fact]
    public async Task SecondConcurrentRunForTheSameServerIsRejected()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Engine.OnBackup = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var runLock = new FileRunLock(_h.Paths);
        var orchestrator = _h.CreateOrchestrator(runLock);

        var first = orchestrator.RunAsync(_h.Server, cancellationToken: Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        var second = await orchestrator.RunAsync(_h.Server, cancellationToken: Token);

        Assert.Equal(BackupRunFailure.RunAlreadyInProgress, second.Failure);
        Assert.True(runLock.IsRunning("erp"));
        release.SetResult();
        Assert.Null((await first).Failure);
        Assert.False(runLock.IsRunning("erp"));
    }

    [Fact]
    public async Task OnlyDatabasesRestrictsTheRunToTheSelectedScope()
    {
        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, onlyDatabases: ["sales", "NotInScope"], cancellationToken: Token);

        Assert.Equal("Sales", Assert.Single(report.Results).Database);
    }

    [Fact]
    public async Task RetentionAndNotificationFailuresDoNotFailTheRun()
    {
        _h.Retention.Failure = new IOException("storage unavailable");
        _h.Notifier.Failure = new InvalidOperationException("smtp down");

        var report = await _h.BackUpAsync(Token);

        Assert.False(report.AnyFailed);
        Assert.Single(_h.Notifier.Sent);
        Assert.Single(_h.History.Reports);
    }

    [Fact]
    public async Task AStoragePrefixWithARelativeSegmentFailsTheCopyNotTheProcess()
    {
        _h.Server.StoragePrefix = "a/../b";

        var report = await _h.BackUpAsync(Token);

        Assert.All(report.Results, r => Assert.Equal(StorageErrorCodes.InvalidKey, r.ErrorCode));
        Assert.Empty(Directory.GetFiles(_h.StagingDirectory));
    }

    [Fact]
    public async Task InvalidServerIdIsRejected()
    {
        var server = new ServerProfile { Id = "../evil" };

        await Assert.ThrowsAsync<ArgumentException>(() => _h.CreateOrchestrator().RunAsync(server, cancellationToken: Token));
    }
    [Fact]
    public async Task CancellationWhileTheEngineWritesRemovesThePartialStagingFile()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _h.Engine.OnBackup = async (database, token) =>
        {
            var request = _h.Engine.Requests.Last(r => r.Database == database);
            await File.WriteAllTextAsync(request.AgentPath, "partial", token);
            cts.Cancel();
            token.ThrowIfCancellationRequested();
        };

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, cancellationToken: cts.Token);

        Assert.True(report.Cancelled);
        Assert.Empty(Directory.GetFiles(_h.StagingDirectory));
        Assert.Equal(0, _h.Bucket("primary").Count);
        Assert.Empty(_h.Catalog.Artifacts);
    }

    [Fact]
    public async Task AFailureWhileTheEngineWritesRemovesThePartialStagingFileAndNamesThePhase()
    {
        _h.Engine.OnBackup = async (database, token) =>
        {
            var request = _h.Engine.Requests.Last(r => r.Database == database);
            await File.WriteAllTextAsync(request.AgentPath, "partial", token);
        };
        _h.Engine.FailBackupFor.Add("Sales");

        var report = await _h.BackUpAsync(Token);

        var sales = report.Results.Single(r => r.Database == "Sales");
        Assert.Equal(BackupStatus.Failed, sales.Status);
        Assert.Equal(BackupPhase.BackingUp, sales.FailedPhase);
        Assert.Equal(BackupStatus.Success, report.Results.Single(r => r.Database == "Hr").Status);
        Assert.False(report.NothingStored);
        Assert.Empty(Directory.GetFiles(_h.StagingDirectory));
    }

    [Fact]
    public async Task WhenEveryTargetFailsTheDatabaseFailsAndTheRunStoresNothing()
    {
        _h.Faults("primary").FailAlways(StorageOperation.Put, _ => StorageFaults.Permanent());

        var report = await _h.BackUpAsync(Token);

        Assert.True(report.NothingStored);
        Assert.Equal(2, report.FailedCount);
        Assert.All(report.Results, r =>
        {
            Assert.Equal(BackupStatus.Failed, r.Status);
            Assert.Equal(BackupPhase.Uploading, r.FailedPhase);
            Assert.Equal(StorageErrorCodes.AccessDenied, Assert.Single(r.Copies).ErrorCode);
        });
        Assert.Empty(Directory.GetFiles(_h.StagingDirectory));
    }

    [Fact]
    public async Task AnEmptySelectionFailsTheRunInsteadOfSucceedingWithNothing()
    {
        var progress = new RecordingProgress<BackupProgress>();

        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, onlyDatabases: ["NotInScope"], progress: progress, cancellationToken: Token);

        Assert.Equal(BackupRunFailure.NothingSelected, report.Failure);
        Assert.True(report.AnyFailed);
        Assert.Empty(report.Results);
        Assert.Equal(0, _h.Retention.Calls);
        Assert.Equal(BackupProgressCode.NothingSelected, progress.Items[^1].Code);
    }

    [Fact]
    public async Task ARetentionFailureIsRecordedOnTheRunWithoutFailingTheBackups()
    {
        _h.Retention.Failure = new IOException("storage unavailable");

        var report = await _h.BackUpAsync(Token);

        Assert.False(report.AnyFailed);
        Assert.Equal(BackupErrorCodes.RetentionFailed, report.RetentionErrorCode);
        Assert.Equal(BackupErrorCodes.RetentionFailed, Assert.Single(_h.History.Reports).RetentionErrorCode);
    }

    [Fact]
    public async Task TheReportNamesWhoStartedTheRun()
    {
        var report = await _h.CreateOrchestrator().RunAsync(_h.Server, startedBy: "operator-1", cancellationToken: Token);

        Assert.Equal("operator-1", report.StartedBy);
        Assert.Null(report.RetentionErrorCode);
    }
}
