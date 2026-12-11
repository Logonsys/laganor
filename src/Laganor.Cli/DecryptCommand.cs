using System.Security.Cryptography;
using Laganor.Core.Crypto;

namespace Laganor.Cli;

internal static class DecryptCommand
{
    public const string Name = "decrypt";
    public const string InOption = "--in";
    public const string OutOption = "--out";
    public const string EscrowOption = "--escrow";
    public const string KeyHexFileOption = "--key-hex-file";
    public const string PassphraseFileOption = "--passphrase-file";
    public const string ForceOption = "--force";
    public const string TempMarker = ".laganor-";
    public const string TempSuffix = ".partial";
    public const string EncryptedSuffix = ".enc";

    private static readonly string[] _valueOptions = [InOption, OutOption, EscrowOption, KeyHexFileOption, PassphraseFileOption];
    private static readonly string[] _flagOptions = [ForceOption];

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        var options = OptionParser.Parse(arguments, position: 2, _valueOptions, _flagOptions);
        var input = Path.GetFullPath(options.Required(InOption));
        var output = Path.GetFullPath(options.Required(OutOption));
        var escrow = options.Value(EscrowOption);
        var keyHexFile = options.Value(KeyHexFileOption);
        var passphraseFile = options.Value(PassphraseFileOption);
        var force = options.Flags.Contains(ForceOption);
        if ((escrow is null) == (keyHexFile is null))
        {
            throw OptionParser.Usage(TextKeys.ErrorKeySource);
        }

        if (passphraseFile is not null && escrow is null)
        {
            throw OptionParser.Usage(TextKeys.ErrorPassphraseFileWithoutEscrow);
        }

        if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase))
        {
            throw OptionParser.Usage(TextKeys.ErrorSameInputOutput);
        }

        if (File.Exists(output) && !force)
        {
            throw OutputExists(output, inner: null);
        }

        var source = EncryptedInput.Open(input);
        await using (source.ConfigureAwait(false))
        {
            var header = await EncryptedInput.ReadHeaderAsync(source, input, cancellationToken).ConfigureAwait(false);
            HeaderFacts.Write(context.Out, context.Text, header);

            using var key = escrow is not null
                ? LoadEscrowKey(Path.GetFullPath(escrow), passphraseFile, header, context)
                : LoadHexKey(Path.GetFullPath(keyHexFile!), header);
            var decompress = Decompresses(input, output);
            var written = await DecryptAsync(header, source, key, output, force, decompress, cancellationToken).ConfigureAwait(false);
            context.Out.WriteLine(context.Text.Format(decompress ? TextKeys.DecryptDecompressed : TextKeys.DecryptSucceeded, written, output));
        }

        return ExitCodes.Success;
    }

    private static MasterKey LoadHexKey(string path, BackupFileHeader header)
    {
        var key = SecretFiles.ReadHexKey(path);
        if (key.Id != header.KeyId)
        {
            var id = key.Id;
            key.Dispose();
            throw WrongKey(id, header.KeyId);
        }

        return key;
    }

    private static MasterKey LoadEscrowKey(string escrowPath, string? passphraseFile, BackupFileHeader header, CliContext context)
    {
        var document = SecretFiles.ReadEscrow(escrowPath);
        try
        {
            var escrowedId = KeyEscrow.ReadKeyId(document);
            if (escrowedId != header.KeyId)
            {
                throw WrongKey(escrowedId, header.KeyId);
            }

            var passphrase = passphraseFile is null
                ? context.Passphrases.Read(context.Text[TextKeys.PassphrasePrompt])
                : SecretFiles.ReadPassphrase(Path.GetFullPath(passphraseFile));
            return KeyEscrow.Import(document, passphrase);
        }
        catch (KeyringException ex)
        {
            throw Failures.From(ex);
        }
    }

    public static bool Decompresses(string input, string output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        var stored = Path.GetFileName(input);
        var name = stored.EndsWith(EncryptedSuffix, StringComparison.OrdinalIgnoreCase) ? stored[..^EncryptedSuffix.Length] : stored;
        return Laganor.Core.Backup.ContentCompression.IsCompressed(name)
               && !output.EndsWith(Laganor.Core.Backup.ContentCompression.ZstdSuffix, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<long> DecryptAsync(
        BackupFileHeader header,
        Stream source,
        MasterKey key,
        string output,
        bool force,
        bool decompress,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(output) ?? Directory.GetCurrentDirectory();
        var temp = Path.Combine(
            directory,
            "." + Path.GetFileName(output) + TempMarker + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)) + TempSuffix);
        try
        {
            long written;
            var destination = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            });
            await using (destination.ConfigureAwait(false))
            {
                await BackupCipher.DecryptAsync(header, source, destination, key, cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
                written = destination.Length;
            }

            if (decompress)
            {
                try
                {
                    await Laganor.Core.Backup.ContentCompression.DecodeInPlaceAsync(temp, Laganor.Core.Backup.ContentCompression.ZstdSuffix, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    throw new CliFailure(ExitCodes.Corrupted, TextKeys.ErrorDecompressFailed, [], ex);
                }

                written = new FileInfo(temp).Length;
            }

            try
            {
                File.Move(temp, output, overwrite: force);
            }
            catch (IOException ex) when (!force && File.Exists(output))
            {
                throw OutputExists(output, ex);
            }

            return written;
        }
        catch (BackupEncryptionException ex)
        {
            TryDelete(temp);
            throw Failures.From(ex);
        }
        catch (Exception ex) when (Failures.IsIo(ex))
        {
            TryDelete(temp);
            throw Failures.Io(output, ex);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static CliFailure WrongKey(KeyId supplied, KeyId needed)
        => new(ExitCodes.WrongKey, TextKeys.ErrorWrongKeyIds, [supplied.ToString(), needed.ToString()]);

    private static CliFailure OutputExists(string output, Exception? inner)
        => new(ExitCodes.OutputExists, TextKeys.ErrorOutputExists, [output], inner);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
