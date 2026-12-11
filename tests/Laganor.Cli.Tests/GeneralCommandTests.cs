using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace Laganor.Cli.Tests;

public sealed partial class GeneralCommandTests : IDisposable
{
    private readonly CliWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task InspectPrintsTheHeaderFactsOnly()
    {
        var result = await Cli.RunAsync(["inspect", "--in", _workspace.EncryptedPath], cancellationToken: Ct);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            [
                "Format version:  1",
                "Algorithm:       AES-256-GCM with HKDF-SHA256 (suite 1)",
                $"Key id:          {_workspace.Key.Id}",
                "Chunk size:      65,536 bytes",
            ],
            Lines(result.Output));
        Assert.Empty(result.Error);
    }

    [Fact]
    public async Task InspectReportsAForeignFile()
    {
        var path = _workspace.Write("notes.txt", "hello");

        var result = await Cli.RunAsync(["inspect", "--in", path], cancellationToken: Ct);

        Assert.Equal(7, result.ExitCode);
        Assert.Empty(result.Output);
    }

    [Fact]
    public async Task InspectNeedsAnInput()
    {
        var result = await Cli.RunAsync(["inspect"], cancellationToken: Ct);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Run 'laganor inspect --help' for usage.", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VersionAndHelpSucceed()
    {
        var version = await Cli.RunAsync(["--version"], cancellationToken: Ct);
        var help = await Cli.RunAsync(["--help"], cancellationToken: Ct);
        var bare = await Cli.RunAsync([], cancellationToken: Ct);
        var decryptHelp = await Cli.RunAsync(["decrypt", "--help"], cancellationToken: Ct);
        var inspectHelp = await Cli.RunAsync(["inspect", "-h"], cancellationToken: Ct);

        Assert.All(new[] { version, help, bare, decryptHelp, inspectHelp }, r => Assert.Equal(0, r.ExitCode));
        Assert.StartsWith("Laganor ", version.Output, StringComparison.Ordinal);
        Assert.Contains("laganor decrypt --in <file.enc>", help.Output, StringComparison.Ordinal);
        Assert.Equal(help.Output, bare.Output);
        Assert.Contains("never accepted as command-line values", decryptHelp.Output, StringComparison.Ordinal);
        Assert.Contains("130  interrupted", decryptHelp.Output, StringComparison.Ordinal);
        Assert.Contains("laganor inspect --in <file.enc>", inspectHelp.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TurkishIsSelectedByTheOptionOrTheVariable()
    {
        var byOption = await Cli.RunAsync(["--lang", "tr", "inspect", "--in", _workspace.EncryptedPath], language: null, cancellationToken: Ct);
        var byVariable = await Cli.RunAsync(["inspect", "--in", _workspace.EncryptedPath], language: "tr-TR", cancellationToken: Ct);
        var optionWins = await Cli.RunAsync(["inspect", "--lang=en", "--in", _workspace.EncryptedPath], language: "tr", cancellationToken: Ct);

        Assert.Equal(0, byOption.ExitCode);
        Assert.Equal(byOption.Output, byVariable.Output);
        Assert.Contains("Bi\u00e7im s\u00fcr\u00fcm\u00fc:     1", byOption.Output, StringComparison.Ordinal);
        Assert.Contains($"Anahtar kimli\u011fi:  {_workspace.Key.Id}", byOption.Output, StringComparison.Ordinal);
        Assert.Contains("Par\u00e7a boyutu:     65.536 bayt", byOption.Output, StringComparison.Ordinal);
        Assert.Contains("Format version:  1", optionWins.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TurkishErrorsAndHelpAreTranslated()
    {
        var help = await Cli.RunAsync(["decrypt", "--help"], language: "tr", cancellationToken: Ct);
        var error = await Cli.RunAsync(["decrypt", "--in", "a.enc"], language: "tr", cancellationToken: Ct);
        var decrypted = await Cli.RunAsync(
            ["decrypt", "--in", _workspace.EncryptedPath, "--out", _workspace.OutputPath, "--key-hex-file", _workspace.KeyHexPath],
            language: "tr",
            cancellationToken: Ct);

        Assert.Contains("\u00c7\u0131k\u0131\u015f kodlar\u0131:", help.Output, StringComparison.Ordinal);
        Assert.Contains("--out zorunludur.", error.Error, StringComparison.Ordinal);
        Assert.Contains("Kullan\u0131m i\u00e7in 'laganor decrypt --help' \u00e7al\u0131\u015ft\u0131r\u0131n.", error.Error, StringComparison.Ordinal);
        Assert.Equal(0, decrypted.ExitCode);
        Assert.Contains("bayt \u00e7\u00f6z\u00fclerek", decrypted.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryTextKeyExistsInBothLanguagesWithMatchingPlaceholders()
    {
        var english = new Text(CultureInfo.GetCultureInfo("en"));
        var turkish = new Text(CultureInfo.GetCultureInfo("tr"));

        foreach (var key in TextKeys.All)
        {
            var en = english[key];
            var tr = turkish[key];
            Assert.False(string.IsNullOrWhiteSpace(en), key);
            Assert.Equal(Placeholders(en), Placeholders(tr));
            if (key != TextKeys.VersionLine)
            {
                Assert.True(en != tr, $"{key} is not translated.");
            }

            Assert.True(en.All(char.IsAscii), $"{key} has non-ASCII English text.");
        }
    }

    private static string[] Lines(string text)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();

    private static string[] Placeholders(string text)
        => PlaceholderPattern().Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal).ToArray();

    [GeneratedRegex(@"\{\d+(:[^}]*)?\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderPattern();
}
