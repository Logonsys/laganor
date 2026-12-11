using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Laganor.Core.Storage;

public static class StorageKey
{
    public const char Separator = '/';
    public const int MaxLength = 1024;
    public const int MaxSegmentLength = 255;

    private const char Replacement = '_';

    private static readonly string[] _reservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    ];

    private static readonly char[] _unportableCharacters = ['\\', ':', '*', '?', '"', '<', '>', '|'];
    private static readonly SearchValues<char> _unportable = SearchValues.Create(_unportableCharacters);

    public static bool IsValid([NotNullWhen(true)] string? key) => Problem(key) is null;

    public static bool IsValidPrefix([NotNullWhen(true)] string? prefix)
    {
        if (prefix is null)
        {
            return false;
        }

        if (prefix.Length == 0)
        {
            return true;
        }

        return Problem(prefix[^1] == Separator ? prefix[..^1] : prefix) is null;
    }

    public static string Validate(string? key)
    {
        if (Problem(key) is { } problem)
        {
            throw new StorageException(
                StorageErrorKind.Permanent,
                StorageErrorCodes.InvalidKey,
                $"The storage key is not valid: {problem}.");
        }

        return key!;
    }

    public static string ValidatePrefix(string? prefix)
    {
        if (!IsValidPrefix(prefix))
        {
            throw new StorageException(StorageErrorKind.Permanent, StorageErrorCodes.InvalidKey, "The storage key prefix is not valid.");
        }

        return prefix;
    }

    public static string Combine(params ReadOnlySpan<string> segments)
    {
        var builder = new StringBuilder();
        foreach (var segment in segments)
        {
            if (builder.Length > 0)
            {
                builder.Append(Separator);
            }

            builder.Append(segment);
        }

        return Validate(builder.ToString());
    }

    public static string ParentOf(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var cut = key.LastIndexOf(Separator);
        return cut < 0 ? "" : key[..cut];
    }

    public static string NameOf(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var cut = key.LastIndexOf(Separator);
        return cut < 0 ? key : key[(cut + 1)..];
    }

    public static string SanitizeSegment(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(char.IsControl(ch) || ch == Separator || Array.IndexOf(_unportableCharacters, ch) >= 0 || char.IsSurrogate(ch)
                ? Replacement
                : ch);
        }

        var end = builder.Length;
        while (end > 0 && builder[end - 1] is '.' or ' ')
        {
            builder[--end] = Replacement;
        }

        var text = builder.ToString();
        if (text.Length == 0)
        {
            return Replacement.ToString();
        }

        if (IsReservedDeviceName(text))
        {
            text = Replacement + text;
        }

        while (Encoding.UTF8.GetByteCount(text) > MaxSegmentLength)
        {
            text = text[..^1];
        }

        return text;
    }

    public static bool IsReservedDeviceName(string segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        var stem = segment;
        var dot = stem.IndexOf('.', StringComparison.Ordinal);
        if (dot >= 0)
        {
            stem = stem[..dot];
        }

        stem = stem.TrimEnd(' ');
        return _reservedDeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsPortableSegment(string segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        return segment.AsSpan().IndexOfAny(_unportable) < 0
               && !segment.EndsWith('.')
               && !segment.EndsWith(' ')
               && !IsReservedDeviceName(segment);
    }

    private static string? Problem(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return "it is empty";
        }

        if (Encoding.UTF8.GetByteCount(key) > MaxLength)
        {
            return $"it is longer than {MaxLength} bytes";
        }

        if (key[0] == Separator)
        {
            return "it is absolute";
        }

        foreach (var ch in key)
        {
            if (char.IsControl(ch) || ch is '\u2028' or '\u2029' or '\uFEFF')
            {
                return "it contains a control character";
            }

            if (ch == '\\')
            {
                return "it contains a backslash";
            }
        }

        if (key.Length >= 2 && key[1] == ':' && char.IsAsciiLetter(key[0]))
        {
            return "it starts with a drive letter";
        }

        foreach (var segment in key.Split(Separator))
        {
            if (segment.Length == 0)
            {
                return "it has an empty segment";
            }

            if (segment is "." or "..")
            {
                return "it has a relative segment";
            }

            if (Encoding.UTF8.GetByteCount(segment) > MaxSegmentLength)
            {
                return $"a segment is longer than {MaxSegmentLength} bytes";
            }
        }

        try
        {
            if (!key.IsNormalized(NormalizationForm.FormC))
            {
                return "it is not in Unicode normalization form C";
            }
        }
        catch (ArgumentException)
        {
            return "it is not valid Unicode";
        }

        return null;
    }
}
