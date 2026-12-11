using Laganor.Core.Crypto;

namespace Laganor.Cli;

internal static class InspectCommand
{
    public const string Name = "inspect";
    public const string InOption = "--in";

    private static readonly string[] _valueOptions = [InOption];

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        var options = OptionParser.Parse(arguments, position: 2, _valueOptions, []);
        var input = Path.GetFullPath(options.Required(InOption));

        var source = EncryptedInput.Open(input);
        await using (source.ConfigureAwait(false))
        {
            var header = await EncryptedInput.ReadHeaderAsync(source, input, cancellationToken).ConfigureAwait(false);
            HeaderFacts.Write(context.Out, context.Text, header);
        }

        return ExitCodes.Success;
    }
}

internal static class EncryptedInput
{
    public static FileStream Open(string path)
    {
        try
        {
            return new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
        }
        catch (Exception ex) when (Failures.IsIo(ex))
        {
            throw Failures.Io(path, ex);
        }
    }

    public static async Task<BackupFileHeader> ReadHeaderAsync(Stream source, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await BackupFileHeader.ReadAsync(source, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupEncryptionException ex)
        {
            throw Failures.From(ex);
        }
        catch (Exception ex) when (Failures.IsIo(ex))
        {
            throw Failures.Io(path, ex);
        }
    }
}
