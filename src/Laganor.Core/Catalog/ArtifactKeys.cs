using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Laganor.Core.Backup;
using Laganor.Core.Storage;

namespace Laganor.Core.Catalog;

public static partial class ArtifactKeys
{
    public const string EncryptedManifestName = "manifest.json.enc";
    public const string PlainManifestName = "manifest.json";
    public const string IdTimestampFormat = "yyyyMMdd'T'HHmmssfff'Z'";

    public static string NewArtifactId(DateTimeOffset utcNow)
    {
        var stamp = utcNow.UtcDateTime.ToString(IdTimestampFormat, CultureInfo.InvariantCulture);
        var random = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        return $"{stamp}-{random}";
    }

    public static bool IsValidArtifactId([NotNullWhen(true)] string? artifactId)
        => artifactId is not null && ArtifactIdPattern().IsMatch(artifactId);

    public static string Folder(string prefix, string unit, string artifactId)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(unit);
        if (!IsValidArtifactId(artifactId))
        {
            throw new ArgumentException($"'{artifactId}' is not a valid artifact id.", nameof(artifactId));
        }

        return StorageKey.Combine(prefix.Trim().Trim(StorageKey.Separator), StorageKey.SanitizeSegment(unit), artifactId);
    }

    public static string DataKey(string folder, string partName, bool encrypted)
        => StorageKey.Combine(folder, StorageKey.SanitizeSegment(encrypted ? BackupFileName.ToEncrypted(partName) : partName));

    public static string ManifestKey(string folder, bool encrypted)
        => StorageKey.Combine(folder, encrypted ? EncryptedManifestName : PlainManifestName);

    public static bool IsManifestKey(string key, out bool encrypted)
    {
        ArgumentNullException.ThrowIfNull(key);
        var name = StorageKey.NameOf(key);
        encrypted = string.Equals(name, EncryptedManifestName, StringComparison.Ordinal);
        return encrypted || string.Equals(name, PlainManifestName, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^\d{8}T\d{9}Z-[0-9a-f]{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex ArtifactIdPattern();
}
