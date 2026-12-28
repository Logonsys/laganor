using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Laganor.Core.Backup;

public sealed record BackupFileInfo(string Database, DateTimeOffset TimestampUtc, string Extension, bool IsEncrypted);

public static partial class BackupFileName
{
    public const string EncryptedSuffix = ".enc";
    public const string TimestampFormat = "yyyyMMdd_HHmmss";
    public const char UtcDesignator = 'Z';
    public const char IdSeparator = '-';
    public const int MaxExtensionLength = 16;

    private const char Replacement = '_';
    private static readonly char[] _forbiddenCharacters = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    public static string Create(string database, DateTimeOffset timestamp, string extension, string? artifactId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        if (!IsValidExtension(extension))
        {
            throw new ArgumentException($"'{extension}' is not a valid backup artifact extension.", nameof(extension));
        }

        var stamp = timestamp.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture);
        var id = artifactId is null ? "" : artifactId[artifactId.LastIndexOf(IdSeparator)..];
        return $"{SanitizeDatabaseName(database)}_{stamp}{UtcDesignator}{id}{extension}";
    }

    public static bool IsValidExtension([NotNullWhen(true)] string? extension)
        => extension is { Length: > 1 and <= MaxExtensionLength }
           && ExtensionPattern().IsMatch(extension)
           && !extension.EndsWith(EncryptedSuffix, StringComparison.Ordinal);

    public static string ToEncrypted(string fileName) => fileName + EncryptedSuffix;

    public static bool IsEncrypted(string fileName)
        => fileName.EndsWith(EncryptedSuffix, StringComparison.Ordinal);

    public static string WithoutEncryptedSuffix(string fileName)
        => IsEncrypted(fileName) ? fileName[..^EncryptedSuffix.Length] : fileName;

    public static bool IsBackupFile(string fileName, IReadOnlyCollection<string> knownExtensions)
        => TryParse(fileName, knownExtensions, out _);

    public static bool TryParse(
        string? fileName,
        IReadOnlyCollection<string> knownExtensions,
        [NotNullWhen(true)] out BackupFileInfo? info)
    {
        ArgumentNullException.ThrowIfNull(knownExtensions);

        info = null;
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        var match = FileNamePattern().Match(fileName);
        if (!match.Success
            || !DateTimeOffset.TryParseExact(
                match.Groups["ts"].Value,
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var timestamp))
        {
            return false;
        }

        var rest = match.Groups["rest"].Value;
        var encrypted = IsEncrypted(rest);
        var extension = encrypted ? rest[..^EncryptedSuffix.Length] : rest;
        if (!IsValidExtension(extension) || !knownExtensions.Contains(extension, StringComparer.Ordinal))
        {
            return false;
        }

        info = new BackupFileInfo(match.Groups["db"].Value, timestamp, extension, encrypted);
        return true;
    }

    public static string SanitizeDatabaseName(string database)
    {
        ArgumentNullException.ThrowIfNull(database);

        return string.Create(database.Length, database, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var ch = source[i];
                span[i] = char.IsControl(ch) || Array.IndexOf(_forbiddenCharacters, ch) >= 0 ? Replacement : ch;
            }
        });
    }

    [GeneratedRegex(@"^(?<db>.+)_(?<ts>\d{8}_\d{6})Z(-[0-9a-f]{8})?(?<rest>\..+)$", RegexOptions.CultureInvariant)]
    private static partial Regex FileNamePattern();

    [GeneratedRegex(@"^(\.[a-z0-9]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionPattern();
}
