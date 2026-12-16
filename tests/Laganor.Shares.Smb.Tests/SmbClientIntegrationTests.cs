using System.Security.Cryptography;
using Laganor.Shares.Smb.Protocol;
using Xunit;

namespace Laganor.Shares.Smb.Tests;

[Collection(SambaTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class SmbClientIntegrationTests
{
    private readonly SambaFixture _samba;

    public SmbClientIntegrationTests(SambaFixture samba) => _samba = samba;

    [Fact]
    public async Task FilesAndFoldersRoundTripOverAnEncryptedConnection()
    {
        var (host, port) = await _samba.StartAsync().ConfigureAwait(true);
        await using var client = await SmbClient.ConnectAsync(Endpoint(host, port), TimeProvider.System, TestContext.Current.CancellationToken).ConfigureAwait(true);
        var token = TestContext.Current.CancellationToken;
        Assert.Equal("3.1.1", client.Dialect);
        Assert.True(client.Encrypted);
        Assert.StartsWith("AES-", client.Cipher, StringComparison.Ordinal);

        await client.CreateDirectoryAsync("erp/restore/run-1", token).ConfigureAwait(true);
        var content = RandomNumberGenerator.GetBytes(20 * 1024 * 1024 + 123);
        var handle = await client.CreateFileAsync("erp/full.bak.partial", overwrite: false, token).ConfigureAwait(true);
        long written = 0;
        while (written < content.Length)
        {
            written += await client.WriteAsync(handle, written, content.AsMemory((int)written), token).ConfigureAwait(true);
        }

        await client.FlushAsync(handle, token).ConfigureAwait(true);
        await client.RenameAsync(handle, "erp/full.bak", replace: false, token).ConfigureAwait(true);
        await client.CloseAsync(handle, token).ConfigureAwait(true);

        var entry = await client.GetAsync("erp/full.bak", token).ConfigureAwait(true);
        Assert.NotNull(entry);
        Assert.Equal(content.Length, entry.Length);
        Assert.False(entry.Directory);
        Assert.Null(await client.GetAsync("erp/full.bak.partial", token).ConfigureAwait(true));

        var read = await client.OpenReadAsync("erp/full.bak", token).ConfigureAwait(true);
        var copy = new byte[content.Length];
        long position = 0;
        while (true)
        {
            var count = await client.ReadAsync(read, position, copy.AsMemory((int)position), token).ConfigureAwait(true);
            if (count == 0)
            {
                break;
            }

            position += count;
        }

        await client.CloseAsync(read, token).ConfigureAwait(true);
        Assert.Equal(content.Length, position);
        Assert.Equal(SHA256.HashData(content), SHA256.HashData(copy));

        var listing = await client.ListAsync("erp", token).ConfigureAwait(true);
        Assert.Contains(listing, e => e.Name == "full.bak" && !e.Directory);
        Assert.Contains(listing, e => e.Name == "restore" && e.Directory);

        var (total, free) = await client.SpaceAsync("", token).ConfigureAwait(true);
        Assert.True(total > 0 && free > 0 && free <= total);

        Assert.True(await client.DeleteFileAsync("erp/full.bak", token).ConfigureAwait(true));
        Assert.False(await client.DeleteFileAsync("erp/full.bak", token).ConfigureAwait(true));
        Assert.True(await client.DeleteDirectoryAsync("erp", token).ConfigureAwait(true));
        Assert.Null(await client.GetAsync("erp", token).ConfigureAwait(true));
    }

    [Fact]
    public async Task AServerThatRequiresEncryptionGetsIt()
    {
        var (host, port) = await _samba.StartAsync(encrypt: "required").ConfigureAwait(true);
        await using var client = await SmbClient.ConnectAsync(Endpoint(host, port, encrypt: false), TimeProvider.System, TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(client.Encrypted);
        await client.CreateDirectoryAsync("probe", TestContext.Current.CancellationToken).ConfigureAwait(true);
    }

    [Theory]
    [InlineData("SMB3_11", "3.1.1")]
    [InlineData("SMB3_02", "3.0.2")]
    [InlineData("SMB3_00", "3.0")]
    [InlineData("SMB2_10", "2.1")]
    [InlineData("SMB2_02", "2.0.2")]
    public async Task EveryDialectSignsWhenTheServerRequiresSigning(string maxProtocol, string dialect)
    {
        var (host, port) = await _samba.StartAsync(signing: "mandatory", encrypt: "off", maxProtocol: maxProtocol).ConfigureAwait(true);
        await using var client = await SmbClient.ConnectAsync(Endpoint(host, port, encrypt: false), TimeProvider.System, TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(dialect, client.Dialect);
        Assert.True(client.Signed);
        Assert.False(client.Encrypted);
        await client.CreateDirectoryAsync("signed", TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.NotNull(await client.GetAsync("signed", TestContext.Current.CancellationToken).ConfigureAwait(true));
    }

    [Fact]
    public async Task AWrongPasswordIsALogonFailureAndNotAGuestSession()
    {
        var (host, port) = await _samba.StartAsync().ConfigureAwait(true);
        var endpoint = Endpoint(host, port) with { Password = "wrong" };

        var error = await Assert.ThrowsAsync<SmbStatusException>(() => SmbClient.ConnectAsync(endpoint, TimeProvider.System, TestContext.Current.CancellationToken)).ConfigureAwait(true);
        Assert.Equal(NtStatus.LogonFailure, error.Status);
    }

    [Fact]
    public async Task AMissingShareAndAReadOnlyShareAreReported()
    {
        var (host, port) = await _samba.StartAsync().ConfigureAwait(true);
        var token = TestContext.Current.CancellationToken;

        var missing = await Assert.ThrowsAsync<SmbStatusException>(() => SmbClient.ConnectAsync(Endpoint(host, port) with { Share = "nothing" }, TimeProvider.System, token)).ConfigureAwait(true);
        Assert.Equal(NtStatus.BadNetworkName, missing.Status);

        await using var client = await SmbClient.ConnectAsync(Endpoint(host, port) with { Share = "readonly" }, TimeProvider.System, token).ConfigureAwait(true);
        var denied = await Assert.ThrowsAsync<SmbStatusException>(() => client.CreateFileAsync("probe.tmp", overwrite: true, token)).ConfigureAwait(true);
        Assert.Equal(NtStatus.AccessDenied, denied.Status);
    }

    private SmbEndpoint Endpoint(string host, int port, bool encrypt = true)
        => new(host, port, "staging", "", SambaFixture.UserName, _samba.Password, encrypt, TimeSpan.FromSeconds(30));
}
