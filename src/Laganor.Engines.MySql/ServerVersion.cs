using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Laganor.Engines.MySql;

public readonly partial record struct ServerVersion(int Major, int Minor, int Patch) : IComparable<ServerVersion>
{
    private const string MariaDbCompatibilityPrefix = "5.5.5-";

    public static bool operator <(ServerVersion left, ServerVersion right) => left.CompareTo(right) < 0;

    public static bool operator >(ServerVersion left, ServerVersion right) => left.CompareTo(right) > 0;

    public static bool operator <=(ServerVersion left, ServerVersion right) => left.CompareTo(right) <= 0;

    public static bool operator >=(ServerVersion left, ServerVersion right) => left.CompareTo(right) >= 0;

    public ServerVersion Series => new(Major, Minor, 0);

    public int CompareTo(ServerVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0)
        {
            return major;
        }

        var minor = Minor.CompareTo(other.Minor);
        return minor != 0 ? minor : Patch.CompareTo(other.Patch);
    }

    public bool SameSeries(ServerVersion other) => Major == other.Major && Minor == other.Minor;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

    public static ServerVersion Parse(string text)
        => TryParse(text, out var version)
            ? version
            : throw new FormatException($"'{text}' is not a server version.");

    public static bool TryParse([NotNullWhen(true)] string? text, out ServerVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith(MariaDbCompatibilityPrefix, StringComparison.Ordinal)
            && trimmed.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[MariaDbCompatibilityPrefix.Length..];
        }

        var match = VersionPattern().Match(trimmed);
        if (!match.Success)
        {
            return false;
        }

        version = new ServerVersion(
            int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture),
            match.Groups["patch"].Success ? int.Parse(match.Groups["patch"].Value, CultureInfo.InvariantCulture) : 0);
        return true;
    }

    [GeneratedRegex(@"^(?<major>\d{1,4})\.(?<minor>\d{1,4})(?:\.(?<patch>\d{1,6}))?", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}
