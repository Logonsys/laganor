using Laganor.Core.Crypto;

namespace Laganor.Cli;

internal static class HeaderFacts
{
    public static void Write(TextWriter output, Text text, BackupFileHeader header)
    {
        output.WriteLine(text.Format(TextKeys.FactFormatVersion, header.FormatVersion));
        output.WriteLine(text.Format(TextKeys.FactAlgorithm, header.AlgorithmSuite));
        output.WriteLine(text.Format(TextKeys.FactKeyId, header.KeyId.ToString()));
        output.WriteLine(text.Format(TextKeys.FactChunkSize, header.ChunkSize));
    }
}
