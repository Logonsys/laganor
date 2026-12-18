using System.Text;

namespace Laganor.Core.Configuration;

public static class ConsoleAddressFile
{
    public static string Content(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        return "[InternetShortcut]\r\nURL=" + url.TrimEnd('/') + "/\r\n";
    }

    public static string LocalUrl(int port) => "https" + Uri.SchemeDelimiter + "localhost:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static bool TryWrite(AppPaths paths, string url)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(Content(url));
        try
        {
            using var stream = new FileStream(paths.ConsoleAddressPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            stream.SetLength(0);
            stream.Write(bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
