namespace Laganor.Cli;

internal sealed record ParsedOptions(IReadOnlyDictionary<string, string> Values, IReadOnlySet<string> Flags)
{
    public string? Value(string name) => Values.GetValueOrDefault(name);

    public string Required(string name)
        => Values.TryGetValue(name, out var value)
            ? value
            : throw OptionParser.Usage(TextKeys.ErrorMissingOption, name);
}

internal static class OptionParser
{
    public const string OptionPrefix = "--";
    public const string HelpOption = "--help";
    public const string ShortHelpOption = "-h";

    private static readonly string[] _secretOptions = ["--key", "--key-hex", "--passphrase", "--password", "--secret"];

    public static bool IsHelp(IReadOnlyList<string> tokens)
        => tokens is [HelpOption] or [ShortHelpOption];

    public static ParsedOptions Parse(
        IReadOnlyList<string> tokens,
        int position,
        IReadOnlyCollection<string> valueOptions,
        IReadOnlyCollection<string> flagOptions)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.StartsWith(OptionPrefix, StringComparison.Ordinal))
            {
                throw Usage(TextKeys.ErrorUnexpectedArgument, position + i);
            }

            var equals = token.IndexOf('=', StringComparison.Ordinal);
            var name = equals < 0 ? token : token[..equals];
            RejectSecretOption(name);
            if (flagOptions.Contains(name))
            {
                if (equals >= 0)
                {
                    throw Usage(TextKeys.ErrorUnexpectedArgument, position + i);
                }

                if (!flags.Add(name))
                {
                    throw Usage(TextKeys.ErrorDuplicateOption, name);
                }

                continue;
            }

            if (!valueOptions.Contains(name))
            {
                throw Usage(TextKeys.ErrorUnknownOption, name);
            }

            string value;
            if (equals >= 0)
            {
                value = token[(equals + 1)..];
            }
            else if (i + 1 < tokens.Count && !tokens[i + 1].StartsWith(OptionPrefix, StringComparison.Ordinal))
            {
                value = tokens[++i];
            }
            else
            {
                throw Usage(TextKeys.ErrorMissingValue, name);
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                throw Usage(TextKeys.ErrorMissingValue, name);
            }

            if (!values.TryAdd(name, value))
            {
                throw Usage(TextKeys.ErrorDuplicateOption, name);
            }
        }

        return new ParsedOptions(values, flags);
    }

    public static string OptionName(string token)
    {
        var equals = token.IndexOf('=', StringComparison.Ordinal);
        return equals < 0 ? token : token[..equals];
    }

    public static void RejectSecretOption(string name)
    {
        if (_secretOptions.Contains(name, StringComparer.Ordinal))
        {
            throw Usage(TextKeys.ErrorSecretArgument, name);
        }
    }

    public static CliFailure Usage(string textKey, params object?[] arguments)
        => new(ExitCodes.Usage, textKey, arguments);
}
