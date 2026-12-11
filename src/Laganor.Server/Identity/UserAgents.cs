namespace Laganor.Server.Identity;

public static class UserAgents
{
    private static readonly (string Marker, string Name)[] _browsers =
    [
        ("Edg/", "Edge"),
        ("EdgA/", "Edge"),
        ("OPR/", "Opera"),
        ("Vivaldi/", "Vivaldi"),
        ("Firefox/", "Firefox"),
        ("FxiOS/", "Firefox"),
        ("CriOS/", "Chrome"),
        ("Chrome/", "Chrome"),
        ("Safari/", "Safari"),
        ("curl/", "curl"),
        ("PowerShell/", "PowerShell"),
        ("python-requests/", "Python"),
    ];

    private static readonly (string Marker, string Name)[] _platforms =
    [
        ("Windows", "Windows"),
        ("iPhone", "iOS"),
        ("iPad", "iPadOS"),
        ("Android", "Android"),
        ("CrOS", "ChromeOS"),
        ("Mac OS X", "macOS"),
        ("Macintosh", "macOS"),
        ("Linux", "Linux"),
    ];

    public static string? Browser(string? userAgent) => Find(userAgent, _browsers);

    public static string? Platform(string? userAgent) => Find(userAgent, _platforms);

    private static string? Find(string? userAgent, (string Marker, string Name)[] candidates)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return null;
        }

        foreach (var (marker, name) in candidates)
        {
            if (userAgent.Contains(marker, StringComparison.Ordinal))
            {
                return name;
            }
        }

        return null;
    }
}
