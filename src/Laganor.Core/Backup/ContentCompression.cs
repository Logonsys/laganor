using Laganor.Core.Internal;
using ZstdSharp;

namespace Laganor.Core.Backup;

public static class ContentCompression
{
    public const string ZstdSuffix = ".zst";
    public const int Level = 3;
    public const string PartialSuffix = ".zst-partial";
    public const string RawSuffix = ".zst-raw";

    private const int BufferSize = 1024 * 1024;

    public static bool IsCompressed(string partName)
    {
        ArgumentNullException.ThrowIfNull(partName);
        return partName.EndsWith(ZstdSuffix, StringComparison.Ordinal);
    }

    public static string DecodedName(string partName)
        => IsCompressed(partName) ? partName[..^ZstdSuffix.Length] : partName;

    public static async Task DecodeInPlaceAsync(string path, string partName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!IsCompressed(partName))
        {
            return;
        }

        var raw = path + RawSuffix;
        File.Move(path, raw, overwrite: true);
        try
        {
            await DecompressAsync(raw, path, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            FileCleanup.TryDelete(raw);
        }
    }

    public static async Task<string> CompressAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var target = path + ZstdSuffix;
        var partial = path + PartialSuffix;
        try
        {
            var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (input.ConfigureAwait(false))
            {
                var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);
                await using (output.ConfigureAwait(false))
                {
                    var compressor = new CompressionStream(output, Level, BufferSize, leaveOpen: true);
                    await using (compressor.ConfigureAwait(false))
                    {
                        await input.CopyToAsync(compressor, BufferSize, cancellationToken).ConfigureAwait(false);
                    }

                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            File.Move(partial, target, overwrite: true);
            File.Delete(path);
            return target;
        }
        catch
        {
            FileCleanup.TryDelete(partial);
            throw;
        }
    }

    public static async Task DecompressAsync(string source, string target, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var partial = target + PartialSuffix;
        try
        {
            var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (input.ConfigureAwait(false))
            {
                var decompressor = new DecompressionStream(input, BufferSize, checkEndOfStream: true, leaveOpen: true);
                await using (decompressor.ConfigureAwait(false))
                {
                    var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);
                    await using (output.ConfigureAwait(false))
                    {
                        await decompressor.CopyToAsync(output, BufferSize, cancellationToken).ConfigureAwait(false);
                        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            File.Move(partial, target, overwrite: true);
        }
        catch (Exception ex) when (ex is ZstdException or EndOfStreamException)
        {
            FileCleanup.TryDelete(partial);
            throw new InvalidDataException($"The compressed backup '{Path.GetFileName(source)}' cannot be decompressed: {ex.Message}", ex);
        }
        catch
        {
            FileCleanup.TryDelete(partial);
            throw;
        }
    }
}
