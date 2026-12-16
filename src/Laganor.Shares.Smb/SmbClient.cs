using System.Buffers.Binary;
using System.Text;
using Laganor.Shares.Smb.Protocol;

namespace Laganor.Shares.Smb;

internal sealed class SmbClient : IAsyncDisposable
{
    private const uint FileReadData = 0x1;
    private const uint FileListDirectory = 0x1;
    private const uint FileWriteData = 0x2;
    private const uint FileAppendData = 0x4;
    private const uint FileReadEa = 0x8;
    private const uint FileWriteEa = 0x10;
    private const uint FileReadAttributes = 0x80;
    private const uint FileWriteAttributes = 0x100;
    private const uint Delete = 0x10000;
    private const uint ReadControl = 0x20000;
    private const uint Synchronize = 0x100000;
    private const uint ShareAll = 0x7;
    private const uint DispositionOpen = 1;
    private const uint DispositionCreate = 2;
    private const uint DispositionOpenIf = 3;
    private const uint DispositionOverwriteIf = 5;
    private const uint OptionDirectory = 0x1;
    private const uint OptionNonDirectory = 0x40;
    private const uint OptionDeleteOnClose = 0x1000;
    private const uint AttributeDirectory = 0x10;
    private const uint AttributeNormal = 0x80;

    private readonly SmbConnection _connection;
    private readonly uint _treeId;

    private SmbClient(SmbConnection connection, uint treeId)
    {
        _connection = connection;
        _treeId = treeId;
    }

    public string Dialect => _connection.Dialect switch
    {
        SmbConnection.Smb202 => "2.0.2",
        SmbConnection.Smb210 => "2.1",
        SmbConnection.Smb300 => "3.0",
        SmbConnection.Smb302 => "3.0.2",
        SmbConnection.Smb311 => "3.1.1",
        _ => "unknown",
    };

    public bool Signed => _connection.Signed;

    public bool Encrypted => _connection.Encrypted;

    public string Cipher => _connection.CipherName;

    public string ServerComputerName => _connection.ServerComputerName;

    public static async Task<SmbClient> ConnectAsync(SmbEndpoint endpoint, TimeProvider time, CancellationToken cancellationToken)
    {
        var connection = await SmbConnection.OpenAsync(endpoint.Host, endpoint.Port, endpoint.Timeout, cancellationToken).ConfigureAwait(false);
        try
        {
            await connection.AuthenticateAsync(endpoint.Host, endpoint.Domain, endpoint.User, endpoint.Password, endpoint.Encrypt, time, cancellationToken).ConfigureAwait(false);
            var (treeId, _) = await connection.TreeConnectAsync(endpoint.Host, endpoint.Share, cancellationToken).ConfigureAwait(false);
            return new SmbClient(connection, treeId);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<SmbEntry?> GetAsync(string path, CancellationToken cancellationToken)
    {
        var (status, handle) = await TryCreateAsync(path, FileReadAttributes | Synchronize, 0, DispositionOpen, 0, cancellationToken).ConfigureAwait(false);
        if (status is NtStatus.ObjectNameNotFound or NtStatus.ObjectPathNotFound)
        {
            return null;
        }

        Check(status, "Opening " + path);
        await CloseAsync(handle, cancellationToken).ConfigureAwait(false);
        return new SmbEntry(Leaf(path), handle.Length, handle.Directory, handle.LastWrite);
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        var parts = Normalize(path).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i <= parts.Length; i++)
        {
            var current = string.Join('\\', parts[..i]);
            var (status, handle) = await TryCreateAsync(current, FileReadAttributes | Synchronize, AttributeDirectory, DispositionOpenIf, OptionDirectory, cancellationToken).ConfigureAwait(false);
            Check(status, "Creating the folder " + current);
            await CloseAsync(handle, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<SmbEntry>> ListAsync(string path, CancellationToken cancellationToken)
    {
        var (status, handle) = await TryCreateAsync(path, FileListDirectory | FileReadAttributes | Synchronize, 0, DispositionOpen, OptionDirectory, cancellationToken).ConfigureAwait(false);
        Check(status, "Opening the folder " + path);
        var entries = new List<SmbEntry>();
        try
        {
            var pattern = Encoding.Unicode.GetBytes("*");
            var first = true;
            while (true)
            {
                var body = new byte[32 + pattern.Length];
                BinaryPrimitives.WriteUInt16LittleEndian(body, 33);
                body[2] = 1;
                body[3] = (byte)(first ? 1 : 0);
                handle.Id.CopyTo(body, 8);
                BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(24), SmbResponse.HeaderSize + 32);
                BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(26), (ushort)pattern.Length);
                var outputLength = (uint)Math.Min(_connection.MaxTransactSize, 65536);
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(28), outputLength);
                pattern.CopyTo(body, 32);
                var response = await _connection.SendAsync(SmbCommand.QueryDirectory, body, _treeId, (int)outputLength, cancellationToken).ConfigureAwait(false);
                first = false;
                if (response.Status == NtStatus.NoMoreFiles)
                {
                    break;
                }

                Check(response.Status, "Listing the folder " + path);
                var buffer = response.Slice(response.UInt16(2), (int)response.UInt32(4));
                ReadEntries(buffer, entries);
            }
        }
        finally
        {
            await CloseAsync(handle, cancellationToken).ConfigureAwait(false);
        }

        return entries;
    }

    public async Task<SmbHandle> OpenReadAsync(string path, CancellationToken cancellationToken)
    {
        var (status, handle) = await TryCreateAsync(path, FileReadData | FileReadAttributes | Synchronize, 0, DispositionOpen, OptionNonDirectory, cancellationToken).ConfigureAwait(false);
        Check(status, "Opening " + path);
        return handle;
    }

    public async Task<SmbHandle> CreateFileAsync(string path, bool overwrite, CancellationToken cancellationToken)
    {
        var access = FileReadData | FileWriteData | FileAppendData | FileReadEa | FileWriteEa | FileReadAttributes | FileWriteAttributes | Delete | ReadControl | Synchronize;
        var (status, handle) = await TryCreateAsync(path, access, AttributeNormal, overwrite ? DispositionOverwriteIf : DispositionCreate, OptionNonDirectory, cancellationToken).ConfigureAwait(false);
        Check(status, "Creating " + path);
        return handle;
    }

    public async Task<SmbHandle> OpenWriteAsync(string path, CancellationToken cancellationToken)
    {
        var access = FileReadData | FileWriteData | FileAppendData | FileReadAttributes | FileWriteAttributes | Synchronize;
        var (status, handle) = await TryCreateAsync(path, access, AttributeNormal, DispositionOpenIf, OptionNonDirectory, cancellationToken).ConfigureAwait(false);
        Check(status, "Opening " + path);
        return handle;
    }

    public async Task<int> ReadAsync(SmbHandle handle, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var length = Math.Min(buffer.Length, _connection.ChunkSize(_connection.MaxReadSize));
        var body = new byte[49];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 49);
        body[2] = 0x50;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), length);
        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(8), offset);
        handle.Id.CopyTo(body, 16);
        var response = await _connection.SendAsync(SmbCommand.Read, body, _treeId, length, cancellationToken).ConfigureAwait(false);
        if (response.Status == NtStatus.EndOfFile)
        {
            return 0;
        }

        Check(response.Status, "Reading");
        var dataOffset = response.Body[2];
        var dataLength = (int)response.UInt32(4);
        if (dataLength > buffer.Length || dataOffset + dataLength > response.Message.Length)
        {
            throw new SmbProtocolException("The server returned more data than requested.");
        }

        response.Message.AsMemory(dataOffset, dataLength).CopyTo(buffer);
        return dataLength;
    }

    public async Task<int> WriteAsync(SmbHandle handle, long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var length = Math.Min(data.Length, _connection.ChunkSize(_connection.MaxWriteSize));
        var body = new byte[48 + length];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 49);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2), SmbResponse.HeaderSize + 48);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), length);
        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(8), offset);
        handle.Id.CopyTo(body, 16);
        data.Span[..length].CopyTo(body.AsSpan(48));
        var response = await _connection.SendAsync(SmbCommand.Write, body, _treeId, length, cancellationToken).ConfigureAwait(false);
        Check(response.Status, "Writing");
        return (int)response.UInt32(4);
    }

    public async Task FlushAsync(SmbHandle handle, CancellationToken cancellationToken)
    {
        var body = new byte[24];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 24);
        handle.Id.CopyTo(body, 8);
        var response = await _connection.SendAsync(SmbCommand.Flush, body, _treeId, 0, cancellationToken).ConfigureAwait(false);
        Check(response.Status, "Flushing");
    }

    public async Task RenameAsync(SmbHandle handle, string newPath, bool replace, CancellationToken cancellationToken)
    {
        var name = Encoding.Unicode.GetBytes(Normalize(newPath));
        var info = new byte[20 + name.Length];
        info[0] = (byte)(replace ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(16), name.Length);
        name.CopyTo(info, 20);
        await SetInfoAsync(handle, 10, info, "Renaming", cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeleteFileAsync(string path, CancellationToken cancellationToken)
    {
        var (status, handle) = await TryCreateAsync(path, Delete | FileReadAttributes | Synchronize, 0, DispositionOpen, OptionNonDirectory | OptionDeleteOnClose, cancellationToken).ConfigureAwait(false);
        if (status is NtStatus.ObjectNameNotFound or NtStatus.ObjectPathNotFound or NtStatus.DeletePending)
        {
            return false;
        }

        Check(status, "Deleting " + path);
        await CloseAsync(handle, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> DeleteDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        var existing = await GetAsync(path, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return false;
        }

        foreach (var entry in await ListAsync(path, cancellationToken).ConfigureAwait(false))
        {
            var child = Normalize(path) + "\\" + entry.Name;
            if (entry.Directory)
            {
                await DeleteDirectoryAsync(child, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await DeleteFileAsync(child, cancellationToken).ConfigureAwait(false);
            }
        }

        var (status, handle) = await TryCreateAsync(path, Delete | FileReadAttributes | Synchronize, 0, DispositionOpen, OptionDirectory | OptionDeleteOnClose, cancellationToken).ConfigureAwait(false);
        if (status is NtStatus.ObjectNameNotFound or NtStatus.ObjectPathNotFound or NtStatus.DeletePending)
        {
            return false;
        }

        Check(status, "Deleting the folder " + path);
        await CloseAsync(handle, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<(long Total, long Free)> SpaceAsync(string path, CancellationToken cancellationToken)
    {
        var (status, handle) = await TryCreateAsync(path, FileReadAttributes | Synchronize, 0, DispositionOpen, OptionDirectory, cancellationToken).ConfigureAwait(false);
        Check(status, "Opening the folder " + path);
        try
        {
            var body = new byte[41];
            BinaryPrimitives.WriteUInt16LittleEndian(body, 41);
            body[2] = 2;
            body[3] = 7;
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), 32);
            handle.Id.CopyTo(body, 24);
            var response = await _connection.SendAsync(SmbCommand.QueryInfo, body, _treeId, 32, cancellationToken).ConfigureAwait(false);
            Check(response.Status, "Reading the free space");
            var info = response.Slice(response.UInt16(2), (int)response.UInt32(4));
            if (info.Length < 32)
            {
                throw new SmbProtocolException("The server sent a short free space answer.");
            }

            var unit = (long)BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(24)) * BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(28));
            return (BinaryPrimitives.ReadInt64LittleEndian(info) * unit, BinaryPrimitives.ReadInt64LittleEndian(info.AsSpan(8)) * unit);
        }
        finally
        {
            await CloseAsync(handle, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task CloseAsync(SmbHandle handle, CancellationToken cancellationToken)
    {
        var body = new byte[24];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 24);
        handle.Id.CopyTo(body, 8);
        var response = await _connection.SendAsync(SmbCommand.Close, body, _treeId, 0, cancellationToken).ConfigureAwait(false);
        Check(response.Status, "Closing");
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    internal static string Normalize(string path) => path.Replace('/', '\\').Trim('\\');

    private async Task<(uint Status, SmbHandle Handle)> TryCreateAsync(string path, uint access, uint attributes, uint disposition, uint options, CancellationToken cancellationToken)
    {
        var name = Encoding.Unicode.GetBytes(Normalize(path));
        var body = new byte[56 + Math.Max(name.Length, 1)];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 57);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(24), access);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(28), attributes);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(32), ShareAll);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(36), disposition);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(40), options);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(44), SmbResponse.HeaderSize + 56);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(46), (ushort)name.Length);
        name.CopyTo(body, 56);
        var response = await _connection.SendAsync(SmbCommand.Create, body, _treeId, 0, cancellationToken).ConfigureAwait(false);
        if (response.Status != NtStatus.Success)
        {
            return (response.Status, default);
        }

        var lastWrite = DateTimeOffset.FromFileTime(response.Int64(24)).ToUniversalTime();
        var handle = new SmbHandle(response.Slice(SmbResponse.HeaderSize + 64, 16), response.Int64(48), (response.UInt32(56) & AttributeDirectory) != 0, lastWrite);
        return (NtStatus.Success, handle);
    }

    private async Task SetInfoAsync(SmbHandle handle, byte infoClass, byte[] info, string operation, CancellationToken cancellationToken)
    {
        var body = new byte[32 + info.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 33);
        body[2] = 1;
        body[3] = infoClass;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), info.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), SmbResponse.HeaderSize + 32);
        handle.Id.CopyTo(body, 16);
        info.CopyTo(body, 32);
        var response = await _connection.SendAsync(SmbCommand.SetInfo, body, _treeId, info.Length, cancellationToken).ConfigureAwait(false);
        Check(response.Status, operation);
    }

    private static void ReadEntries(byte[] buffer, List<SmbEntry> entries)
    {
        var offset = 0;
        while (offset + 64 <= buffer.Length)
        {
            var next = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset));
            var nameLength = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset + 60));
            if (nameLength < 0 || offset + 64 + nameLength > buffer.Length)
            {
                throw new SmbProtocolException("The server sent a malformed folder listing.");
            }

            var name = Encoding.Unicode.GetString(buffer, offset + 64, nameLength);
            if (name is not ("." or ".."))
            {
                var attributes = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 56));
                var lastWrite = DateTimeOffset.FromFileTime(BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(offset + 24))).ToUniversalTime();
                entries.Add(new SmbEntry(name, BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(offset + 40)), (attributes & AttributeDirectory) != 0, lastWrite));
            }

            if (next <= 0)
            {
                break;
            }

            offset += next;
        }
    }

    private static string Leaf(string path)
    {
        var normalized = Normalize(path);
        var index = normalized.LastIndexOf('\\');
        return index < 0 ? normalized : normalized[(index + 1)..];
    }

    private static void Check(uint status, string operation)
    {
        if (status != NtStatus.Success)
        {
            throw new SmbStatusException(status, operation);
        }
    }
}

internal readonly record struct SmbHandle(byte[] Id, long Length, bool Directory, DateTimeOffset LastWrite);

internal sealed record SmbEntry(string Name, long Length, bool Directory, DateTimeOffset LastWrite);

internal sealed record SmbEndpoint(string Host, int Port, string Share, string Domain, string User, string Password, bool Encrypt, TimeSpan Timeout)
{
    public override string ToString() => $"{Host}:{Port}/{Share}";
}
