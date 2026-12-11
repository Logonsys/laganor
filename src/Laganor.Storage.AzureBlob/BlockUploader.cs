using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Laganor.Core.Storage;

namespace Laganor.Storage.AzureBlob;

internal interface IBlockStager
{
    Task StageAsync(string blockId, ReadOnlyMemory<byte> block, CancellationToken cancellationToken);
}

internal sealed record BlockUploadResult(IReadOnlyList<string> BlockIds, long Length, byte[] Sha256);

internal sealed class BlockUploader
{
    public const int MaxBlockAttempts = 3;

    private static readonly TimeSpan _blockRetryDelay = TimeSpan.FromSeconds(1);

    private readonly IBlockStager _stager;
    private readonly long _initialBlockSize;
    private readonly int _concurrency;
    private readonly TimeProvider _time;
    private readonly byte[] _nonce = RandomNumberGenerator.GetBytes(16);
    private long _bufferedBytes;
    private long _peakBufferedBytes;

    public BlockUploader(IBlockStager stager, long initialBlockSize, int concurrency, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(stager);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThan(initialBlockSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1);
        _stager = stager;
        _initialBlockSize = initialBlockSize;
        _concurrency = concurrency;
        _time = time;
    }

    public long PeakBufferedBytes => Interlocked.Read(ref _peakBufferedBytes);

    public static string BlockId(ReadOnlySpan<byte> nonce, int index)
    {
        Span<byte> raw = stackalloc byte[20];
        nonce[..16].CopyTo(raw);
        BinaryPrimitives.WriteInt32BigEndian(raw[16..], index);
        return Convert.ToBase64String(raw);
    }

    public async Task<BlockUploadResult> UploadAsync(Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var failure = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(_concurrency, _concurrency);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var ids = new List<string>();
        var uploads = new List<Task>();
        long length = 0;
        Exception? readFailure = null;

        try
        {
            for (var index = 0; ; index++)
            {
                await slots.WaitAsync(failure.Token).ConfigureAwait(false);
                var size = (int)BlockPlan.BlockSize(_initialBlockSize, index);
                var buffer = Rent(size);
                int filled;
                try
                {
                    filled = await FillAsync(content, buffer, size, failure.Token).ConfigureAwait(false);
                    if (filled > 0 && index >= BlockPlan.MaxBlocks)
                    {
                        throw new StorageException(
                            StorageErrorKind.Permanent,
                            StorageErrorCodes.ObjectTooLarge,
                            $"The object needs more than {BlockPlan.MaxBlocks} blocks.");
                    }
                }
                catch
                {
                    Return(buffer, size);
                    slots.Release();
                    throw;
                }

                if (filled == 0)
                {
                    Return(buffer, size);
                    slots.Release();
                    break;
                }

                hash.AppendData(buffer, 0, filled);
                length += filled;
                var id = BlockId(_nonce, index);
                ids.Add(id);
                uploads.Add(StageAsync(id, buffer, size, filled, slots, failure));
                if (filled < size)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            readFailure = ex;
            await failure.CancelAsync().ConfigureAwait(false);
        }

        var all = Task.WhenAll(uploads);
        try
        {
            await all.ConfigureAwait(false);
        }
        catch (Exception) when (all.IsFaulted || all.IsCanceled)
        {
            _ = all.Exception;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var stageFailure = uploads
            .Where(u => u.IsFaulted)
            .Select(u => u.Exception!.InnerException!)
            .FirstOrDefault(e => e is not OperationCanceledException);
        if (readFailure is not null and not OperationCanceledException)
        {
            ExceptionDispatchInfo.Throw(readFailure);
        }

        if (stageFailure is not null)
        {
            ExceptionDispatchInfo.Throw(stageFailure);
        }

        if (readFailure is not null)
        {
            ExceptionDispatchInfo.Throw(readFailure);
        }

        if (!all.IsCompletedSuccessfully)
        {
            throw new OperationCanceledException("A block upload was cancelled.");
        }

        return new BlockUploadResult(ids, length, hash.GetHashAndReset());
    }

    private static async Task<int> FillAsync(Stream content, byte[] buffer, int size, CancellationToken cancellationToken)
    {
        var filled = 0;
        while (filled < size)
        {
            var read = await content.ReadAsync(buffer.AsMemory(filled, size - filled), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            filled += read;
        }

        return filled;
    }

    private async Task StageAsync(string id, byte[] buffer, int size, int filled, SemaphoreSlim slots, CancellationTokenSource failure)
    {
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await _stager.StageAsync(id, buffer.AsMemory(0, filled), failure.Token).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (attempt < MaxBlockAttempts
                                           && !failure.IsCancellationRequested
                                           && AzureBlobErrors.Map(ex, failure.Token).IsTransient)
                {
                    await Task.Delay(_blockRetryDelay * attempt, _time, failure.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !failure.IsCancellationRequested)
        {
            await failure.CancelAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            Return(buffer, size);
            slots.Release();
        }
    }

    private byte[] Rent(int size)
    {
        var current = Interlocked.Add(ref _bufferedBytes, size);
        var peak = Interlocked.Read(ref _peakBufferedBytes);
        while (current > peak)
        {
            var seen = Interlocked.CompareExchange(ref _peakBufferedBytes, current, peak);
            if (seen == peak)
            {
                break;
            }

            peak = seen;
        }

        return ArrayPool<byte>.Shared.Rent(size);
    }

    private void Return(byte[] buffer, int size)
    {
        ArrayPool<byte>.Shared.Return(buffer);
        Interlocked.Add(ref _bufferedBytes, -size);
    }
}
