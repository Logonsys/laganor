using System.Net.Sockets;
using Laganor.Core.Staging;
using Laganor.Shares.Smb.Protocol;

namespace Laganor.Shares.Smb;

public sealed class SmbStagingShareConnector : IStagingShareConnector
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    private readonly TimeProvider _time;

    public SmbStagingShareConnector(TimeProvider time) => _time = time;

    public async Task<IStagingShareSession> ConnectAsync(StagingShareEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var smb = new SmbEndpoint(endpoint.Host, endpoint.Port, endpoint.Share, endpoint.Domain, endpoint.UserName, endpoint.Password, true, DefaultTimeout);
        SmbClient client;
        try
        {
            client = await SmbClient.ConnectAsync(smb, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SmbErrors.Map(exception, endpoint.ToString()) is { } mapped)
        {
            throw mapped;
        }

        if (endpoint.RequireEncryption && !client.Encrypted)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw new StagingShareException(StagingShareCodes.NotEncrypted, $"The SMB server {endpoint} did not agree to encrypt the connection.");
        }

        return new SmbStagingShareSession(client, endpoint.ToString());
    }
}

internal sealed class SmbStagingShareSession : IStagingShareSession
{
    private readonly SmbClient _client;
    private readonly string _address;

    public SmbStagingShareSession(SmbClient client, string address)
    {
        _client = client;
        _address = address;
        Connection = new StagingShareConnection(client.Dialect, client.Signed, client.Encrypted, client.Cipher, client.ServerComputerName);
    }

    public StagingShareConnection Connection { get; }

    public Task CreateFolderAsync(string path, CancellationToken cancellationToken = default)
        => Guard(() => _client.CreateDirectoryAsync(path, cancellationToken));

    public Task<StagingShareEntry?> GetAsync(string path, CancellationToken cancellationToken = default)
        => Guard(async () => await _client.GetAsync(path, cancellationToken).ConfigureAwait(false) is { } entry ? Entry(entry) : null);

    public Task<IReadOnlyList<StagingShareEntry>> ListAsync(string path, CancellationToken cancellationToken = default)
        => Guard<IReadOnlyList<StagingShareEntry>>(async () => [.. (await _client.ListAsync(path, cancellationToken).ConfigureAwait(false)).Select(Entry)]);

    public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken = default)
        => Guard<Stream>(async () =>
        {
            var handle = await _client.OpenReadAsync(path, cancellationToken).ConfigureAwait(false);
            return new SmbFileStream(_client, handle, offset, writable: false, _address);
        });

    public Task<Stream> OpenWriteAsync(string path, long offset, CancellationToken cancellationToken = default)
        => Guard<Stream>(async () =>
        {
            var handle = offset == 0
                ? await _client.CreateFileAsync(path, overwrite: true, cancellationToken).ConfigureAwait(false)
                : await _client.OpenWriteAsync(path, cancellationToken).ConfigureAwait(false);
            return new SmbFileStream(_client, handle, offset, writable: true, _address);
        });

    public Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
        => Guard(() => _client.DeleteFileAsync(path, cancellationToken));

    public Task<bool> DeleteFolderAsync(string path, CancellationToken cancellationToken = default)
        => Guard(() => _client.DeleteDirectoryAsync(path, cancellationToken));

    public Task<StagingShareSpace> SpaceAsync(string path, CancellationToken cancellationToken = default)
        => Guard(async () =>
        {
            var (total, free) = await _client.SpaceAsync(path, cancellationToken).ConfigureAwait(false);
            return new StagingShareSpace(total, free);
        });

    public ValueTask DisposeAsync() => _client.DisposeAsync();

    private static StagingShareEntry Entry(SmbEntry entry) => new(entry.Name, entry.Length, entry.Directory, entry.LastWrite);

    private async Task Guard(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception exception) when (SmbErrors.Map(exception, _address) is { } mapped)
        {
            throw mapped;
        }
    }

    private async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception exception) when (SmbErrors.Map(exception, _address) is { } mapped)
        {
            throw mapped;
        }
    }
}

internal static class SmbErrors
{
    public static StagingShareException? Map(Exception exception, string address) => exception switch
    {
        StagingShareException => null,
        SmbStatusException status => new StagingShareException(Code(status.Status), $"{status.Message} ({address})", status),
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } socket
            => new StagingShareException(StagingShareCodes.NameUnresolved, $"The name of {address} cannot be resolved.", socket),
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } socket
            => new StagingShareException(StagingShareCodes.Refused, $"{address} refused the connection.", socket),
        SocketException socket => new StagingShareException(StagingShareCodes.Unreachable, $"{address} cannot be reached: {socket.SocketErrorCode}.", socket),
        OperationCanceledException => null,
        TimeoutException timeout => new StagingShareException(StagingShareCodes.Unreachable, $"{address} did not answer in time.", timeout),
        IOException io => new StagingShareException(StagingShareCodes.Interrupted, $"The connection to {address} broke: {io.Message}", io),
        SmbProtocolException protocol => new StagingShareException(StagingShareCodes.Failed, $"{address}: {protocol.Message}", protocol),
        _ => null,
    };

    public static string Code(uint status) => status switch
    {
        NtStatus.LogonFailure => StagingShareCodes.SignInFailed,
        NtStatus.PasswordExpired => StagingShareCodes.PasswordExpired,
        NtStatus.PasswordMustChange => StagingShareCodes.PasswordMustChange,
        NtStatus.AccountLockedOut => StagingShareCodes.AccountLocked,
        NtStatus.AccountDisabled => StagingShareCodes.AccountDisabled,
        NtStatus.AccountRestriction or NtStatus.InvalidLogonHours or NtStatus.InvalidWorkstation or NtStatus.LogonTypeNotGranted or NtStatus.AccountExpired
            => StagingShareCodes.AccountRestricted,
        NtStatus.BadNetworkName => StagingShareCodes.NotFound,
        NtStatus.AccessDenied => StagingShareCodes.AccessDenied,
        NtStatus.DiskFull => StagingShareCodes.DiskFull,
        NtStatus.ObjectNameNotFound or NtStatus.ObjectPathNotFound => StagingShareCodes.FileMissing,
        NtStatus.NotSupported => StagingShareCodes.DialectUnsupported,
        NtStatus.NetworkNameDeleted or NtStatus.NetworkSessionExpired or NtStatus.UserSessionDeleted => StagingShareCodes.Interrupted,
        _ => StagingShareCodes.Failed,
    };
}
