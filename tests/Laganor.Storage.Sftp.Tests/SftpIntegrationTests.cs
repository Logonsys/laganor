using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Catalog;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.Sftp.Tests;

[Collection(SftpTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class SftpContractTests(SftpFixture sftp) : StorageContractTests
{
    protected override async Task<IBackupStorage> CreateStorageAsync()
        => sftp.Create(sftp.Settings(await sftp.FreshRootAsync()));
}

[Collection(SftpTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class SftpPrivateKeyContractTests(SftpFixture sftp) : StorageContractTests
{
    protected override int LargeObjectSize => 2 * 1024 * 1024;

    protected override async Task<IBackupStorage> CreateStorageAsync()
        => sftp.Create(
            sftp.Settings(await sftp.FreshRootAsync(), authentication: "private-key"),
            new SftpFixture.Secrets { [SftpSettings.PrivateKeySecret] = sftp.PrivateKeyPem });
}

[Collection(SftpTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class SftpIntegrationTests(SftpFixture sftp)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void TheScannedHostKeyIsAnOpenSshSha256Fingerprint()
    {
        Assert.StartsWith("SHA256:", sftp.Fingerprint, StringComparison.Ordinal);
        Assert.NotNull(SftpSettings.NormalizeFingerprint(sftp.Fingerprint));
    }

    [Fact]
    public async Task AnEncryptedPrivateKeySignsInWithItsPassphrase()
    {
        await using var storage = sftp.Create(
            sftp.Settings(await sftp.FreshRootAsync(), authentication: "private-key"),
            new SftpFixture.Secrets
            {
                [SftpSettings.PrivateKeySecret] = sftp.EncryptedPrivateKeyPem,
                [SftpSettings.PassphraseSecret] = SftpFixture.KeyPassphrase,
            });
        var probe = await storage.ProbeAsync(Token);
        Assert.True(probe.Succeeded, probe.ErrorCode + " " + probe.Detail);
    }

    [Fact]
    public void AWrongPassphraseIsAnUnreadableKeyAndNothingIsSent()
    {
        var error = Assert.Throws<StorageException>(() => sftp.Create(
            sftp.Settings(authentication: "private-key"),
            new SftpFixture.Secrets
            {
                [SftpSettings.PrivateKeySecret] = sftp.EncryptedPrivateKeyPem,
                [SftpSettings.PassphraseSecret] = "wrong passphrase",
            }));
        Assert.Equal(SftpCodes.PrivateKeyInvalid, error.Code);
        Assert.DoesNotContain("wrong passphrase", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangedHostKeyIsAHardFailureAndNoCredentialIsTried()
    {
        var other = "SHA256:" + Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes("another server"))).TrimEnd('=');
        await using var storage = sftp.Create(sftp.Settings(fingerprint: other));
        var probe = await storage.ProbeAsync(Token);
        Assert.False(probe.Succeeded);
        Assert.Equal(SftpCodes.HostKeyMismatch, probe.ErrorCode);
        Assert.Contains(sftp.Fingerprint, probe.Detail, StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("a/b.bin", new MemoryStream([1, 2, 3]), cancellationToken: Token));
        Assert.Equal(SftpCodes.HostKeyMismatch, error.Code);
        Assert.Equal(StorageErrorKind.Authentication, error.Kind);
    }

    [Fact]
    public void AnUnpinnedHostKeyIsRefusedBeforeAnyConnection()
    {
        var provider = new SftpStorageProvider(TimeProvider.System);
        var diagnostics = provider.Validate(SftpFixture.Target(sftp.Settings(pin: false)));
        Assert.Contains(diagnostics, d => d.Code == SftpCodes.HostKeyNotPinned);
        Assert.Throws<StorageException>(() => provider.Create(SftpFixture.Target(sftp.Settings(pin: false)), sftp.PasswordSecrets()));
    }

    [Fact]
    public async Task AWrongPasswordIsAnAuthenticationFailureWithoutThePassword()
    {
        await using var storage = sftp.Create(sftp.Settings(), sftp.PasswordSecrets("not-the-password"));
        var probe = await storage.ProbeAsync(Token);
        Assert.Equal(SftpCodes.AuthenticationFailed, probe.ErrorCode);
        Assert.True(probe.Reachable);
        Assert.DoesNotContain("not-the-password", probe.Detail ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheProbeWritesAMebibyteReportsFreeSpaceAndTheClockAndLeavesNothing()
    {
        var root = await sftp.FreshRootAsync();
        await using var storage = sftp.Create(sftp.Settings(root));
        var probe = await storage.ProbeAsync(Token);
        Assert.True(probe.Succeeded, probe.ErrorCode + " " + probe.Detail);
        Assert.Equal(SftpBackupStorage.ProbeSize, probe.ProbeBytes);
        Assert.True(probe.FreeBytes > 0);
        Assert.NotNull(probe.ClockSkew);
        Assert.True(probe.ClockSkew!.Value.Duration() < TimeSpan.FromMinutes(1));
        Assert.Empty(await sftp.ExecAsync("sh", "-c", $"ls -A /home/{SftpFixture.UserName}{root}"));
    }

    [Fact]
    public async Task AMissingRootIsReportedByTheProbe()
    {
        await using var storage = sftp.Create(sftp.Settings(SftpFixture.Root + "/missing-" + Guid.NewGuid().ToString("N")[..6]));
        var probe = await storage.ProbeAsync(Token);
        Assert.Equal(SftpCodes.RootMissing, probe.ErrorCode);
    }

    [Fact]
    public async Task AnUploadIsWrittenUnderATemporaryNameAndOnlyPublishedWhenComplete()
    {
        var root = await sftp.FreshRootAsync();
        await using var storage = sftp.Create(sftp.Settings(root));
        var gate = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var source = new GatedStream(RandomNumberGenerator.GetBytes(3 * 1024 * 1024), 1024 * 1024, gate, release.Task);
        var put = storage.PutAsync("unit/artifact/data.bin", source, cancellationToken: Token);
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        var listing = await sftp.ExecAsync("sh", "-c", $"ls -A /home/{SftpFixture.UserName}{root}/unit/artifact");
        Assert.Contains(SftpBackupStorage.PartialPrefix, listing, StringComparison.Ordinal);
        Assert.DoesNotContain("data.bin", listing, StringComparison.Ordinal);
        Assert.Null(await storage.StatAsync("unit/artifact/data.bin", Token));
        Assert.Empty(await Collect(storage.ListAsync("", Token)));
        release.SetResult();
        var stored = await put;
        Assert.Equal(3 * 1024 * 1024, stored.SizeBytes);
        var after = await sftp.ExecAsync("sh", "-c", $"ls -A /home/{SftpFixture.UserName}{root}/unit/artifact");
        Assert.Equal("data.bin", after.Trim());
    }

    [Fact]
    public async Task AFailedUploadRemovesItsTemporaryFileAndARetryStartsAgain()
    {
        var root = await sftp.FreshRootAsync();
        await using var storage = sftp.Create(sftp.Settings(root));
        await Assert.ThrowsAnyAsync<Exception>(() => storage.PutAsync("unit/x/data.bin", new FailingStream(512 * 1024), cancellationToken: Token));
        Assert.DoesNotContain(SftpBackupStorage.PartialPrefix, await sftp.ExecAsync("sh", "-c", $"ls -RA /home/{SftpFixture.UserName}{root}"), StringComparison.Ordinal);
        var payload = RandomNumberGenerator.GetBytes(700_000);
        await storage.PutAsync("unit/x/data.bin", new MemoryStream(payload), cancellationToken: Token);
        await using var read = await storage.OpenReadAsync("unit/x/data.bin", 0, Token);
        using var copy = new MemoryStream();
        await read.CopyToAsync(copy, Token);
        Assert.Equal(payload, copy.ToArray());
    }

    [Fact]
    public async Task ManifestsAndDataAreListedTheWayTheCatalogRebuildExpects()
    {
        var root = await sftp.FreshRootAsync();
        await using var storage = sftp.Create(sftp.Settings(root));
        var folder = ArtifactKeys.Folder("source-a", "db1", ArtifactKeys.NewArtifactId(DateTimeOffset.UtcNow));
        await storage.PutAsync(ArtifactKeys.DataKey(folder, "db1.bak", encrypted: true), new MemoryStream([1, 2, 3]), cancellationToken: Token);
        await storage.PutAsync(ArtifactKeys.ManifestKey(folder, encrypted: true), new MemoryStream([4, 5]), cancellationToken: Token);
        var listed = await Collect(storage.ListAsync("source-a/", Token));
        Assert.Equal(2, listed.Count);
        Assert.Single(listed, o => ArtifactKeys.IsManifestKey(o.Key, out var encrypted) && encrypted);
        Assert.True(await storage.DeleteAsync(ArtifactKeys.ManifestKey(folder, encrypted: true), Token));
        Assert.True(await storage.DeleteAsync(ArtifactKeys.DataKey(folder, "db1.bak", encrypted: true), Token));
        Assert.Empty(await sftp.ExecAsync("sh", "-c", $"ls -A /home/{SftpFixture.UserName}{root}"));
    }

    [Fact]
    public async Task ThePreflightConfirmsTheHostKeyAndWarnsAboutAWorldWritableFolder()
    {
        var root = await sftp.FreshRootAsync();
        await sftp.ExecAsync("chmod", "777", $"/home/{SftpFixture.UserName}{root}");
        var report = await StoragePreflight.RunAsync(
            new SftpStorageProvider(TimeProvider.System),
            SftpFixture.Target(sftp.Settings(root)),
            sftp.PasswordSecrets(),
            TimeProvider.System,
            cancellationToken: Token);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.WriteReadDelete && c.Status == CheckStatus.Ok);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.HostKey && c.Status == CheckStatus.Ok && c.Arguments![StorageCheckArguments.Fingerprint] == sftp.Fingerprint);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.FreeSpace && c.Status == CheckStatus.Ok);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.Clock && c.Status == CheckStatus.Ok);
        var permissions = Assert.Single(report.Checks, c => c.Kind == StorageCheckKinds.Permissions);
        Assert.Equal(CheckStatus.Warning, permissions.Status);
        Assert.Contains(SftpCodes.ReasonOthersWrite, permissions.Arguments![StorageCheckArguments.Reasons], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePreflightOfAPrivateFolderHasNoWarning()
    {
        var report = await StoragePreflight.RunAsync(
            new SftpStorageProvider(TimeProvider.System),
            SftpFixture.Target(sftp.Settings(await sftp.FreshRootAsync())),
            sftp.PasswordSecrets(),
            TimeProvider.System,
            cancellationToken: Token);
        Assert.Equal(0, report.Errors);
        Assert.Equal(0, report.Warnings);
    }

    private static async Task<List<StoredObject>> Collect(IAsyncEnumerable<StoredObject> items)
    {
        var list = new List<StoredObject>();
        await foreach (var item in items)
        {
            list.Add(item);
        }

        return list;
    }

    private sealed class GatedStream(byte[] data, int gateAt, TaskCompletionSource reached, Task release) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= gateAt && !release.IsCompleted)
            {
                reached.TrySetResult();
                await release.WaitAsync(cancellationToken);
            }

            var count = Math.Min(buffer.Length, data.Length - _position);
            if (_position < gateAt)
            {
                count = Math.Min(count, gateAt - _position);
            }

            data.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingStream(int failAfter) : Stream
    {
        private int _position;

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
            if (_position >= failAfter)
            {
                throw new IOException("The source failed.");
            }

            var length = Math.Min(count, failAfter - _position);
            _position += length;
            return length;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
