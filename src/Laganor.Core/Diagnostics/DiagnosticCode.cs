namespace Laganor.Core.Diagnostics;

public static class DiagnosticCode
{
    public const string CoreNamespace = "core";
    public const char Separator = '.';

    public static string Create(string codeNamespace, string name)
    {
        var code = $"{codeNamespace}{Separator}{name}";
        if (!IsValid(code))
        {
            throw new ArgumentException($"'{code}' is not a valid diagnostic code.", nameof(name));
        }

        return code;
    }

    public static bool IsValid(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return false;
        }

        var cut = code.IndexOf(Separator, StringComparison.Ordinal);
        return cut > 0 && IsValidSegment(code[..cut]) && IsValidName(code[(cut + 1)..]);
    }

    public static string NamespaceOf(string code)
    {
        if (!IsValid(code))
        {
            throw new ArgumentException($"'{code}' is not a valid diagnostic code.", nameof(code));
        }

        return code[..code.IndexOf(Separator, StringComparison.Ordinal)];
    }

    public static bool IsValidSegment(string? segment)
    {
        if (string.IsNullOrEmpty(segment) || segment[0] == '-' || segment[^1] == '-')
        {
            return false;
        }

        foreach (var ch in segment)
        {
            if (ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidName(string name)
        => name.Split(Separator).All(IsValidSegment);
}
