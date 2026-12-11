using System.Globalization;

namespace Laganor.Core.Configuration;

public sealed class ClockOptions
{
    public const string DefaultServer = "pool.ntp.org";
    public const int DefaultPort = 123;
    public const int MaxServerLength = 255;

    public bool Enabled { get; set; } = true;

    public string Server { get; set; } = DefaultServer;

    public static bool TryParseServer(string? value, out string host, out int port)
    {
        host = "";
        port = DefaultPort;
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxServerLength || value != value.Trim())
        {
            return false;
        }

        var text = value;
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']', StringComparison.Ordinal);
            if (close < 0)
            {
                return false;
            }

            host = text[1..close];
            var rest = text[(close + 1)..];
            if (rest.Length > 0 && !(rest.StartsWith(':') && TryParsePort(rest[1..], out port)))
            {
                return false;
            }

            return Uri.CheckHostName(host) == UriHostNameType.IPv6;
        }

        var colon = text.LastIndexOf(':');
        if (colon >= 0 && text.IndexOf(':', StringComparison.Ordinal) == colon)
        {
            if (!TryParsePort(text[(colon + 1)..], out port))
            {
                return false;
            }

            text = text[..colon];
        }

        host = text;
        return Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;
    }

    private static bool TryParsePort(string value, out int port)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;
}
