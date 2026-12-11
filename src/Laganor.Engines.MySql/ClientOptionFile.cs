using System.Globalization;
using System.Text;
using Laganor.Core;
using Laganor.Core.Engines;
using Laganor.Core.Platform;

namespace Laganor.Engines.MySql;

public static class OptionFileContent
{
    public const long ClientMaxAllowedPacket = 1024L * 1024 * 1024;

    public static string Build(
        EngineFlavor flavor,
        ConnectionTarget target,
        ConnectionCredential credential,
        string? database = null)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);

        var text = new StringBuilder();
        text.Append("[client]\n");
        Line(text, "user", Quote(credential.UserName));
        Line(text, "password", Quote(credential.Password));
        switch (target.Transport)
        {
            case ConnectionTransport.Socket:
                Line(text, "protocol", "SOCKET");
                Line(text, "socket", Quote(target.SocketPath!));
                break;
            case ConnectionTransport.Pipe:
                Line(text, "protocol", "PIPE");
                Line(text, "host", Quote(target.Host));
                Line(text, "socket", Quote(target.SocketPath!));
                break;
            default:
                Line(text, "protocol", "TCP");
                Line(text, "host", Quote(target.Host));
                Line(text, "port", target.Port.ToString(CultureInfo.InvariantCulture));
                break;
        }

        Line(text, "loose-default-character-set", "utf8mb4");
        Line(text, "loose-max-allowed-packet", ClientMaxAllowedPacket.ToString(CultureInfo.InvariantCulture));
        foreach (var (name, value) in TlsOptions(flavor, target))
        {
            Line(text, name, value);
        }

        if (!flavor.IsMariaDb && target.AllowPublicKeyRetrieval)
        {
            Line(text, "loose-get-server-public-key", null);
        }

        text.Append("[mysql]\n");
        Line(text, "connect-timeout", target.ConnectTimeoutSeconds.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(database))
        {
            Line(text, "database", Quote(database));
        }

        return text.ToString();
    }

    public static IReadOnlyList<(string Name, string? Value)> TlsOptions(EngineFlavor flavor, ConnectionTarget target)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(target);

        var options = new List<(string, string?)>();
        if (flavor.IsMariaDb)
        {
            switch (target.TlsMode)
            {
                case TlsMode.None:
                    options.Add(("skip-ssl", null));
                    break;
                case TlsMode.Preferred:
                    options.Add(("loose-ssl-verify-server-cert", "0"));
                    break;
                case TlsMode.Required:
                    options.Add(("ssl", null));
                    options.Add(("loose-ssl-verify-server-cert", "0"));
                    break;
                case TlsMode.VerifyCa:
                    options.Add(("ssl", null));
                    options.Add(("ssl-ca", Quote(target.TlsCaPath!)));
                    options.Add(("loose-ssl-verify-server-cert", "0"));
                    break;
                case TlsMode.VerifyFull:
                    options.Add(("ssl", null));
                    options.Add(("ssl-ca", Quote(target.TlsCaPath!)));
                    options.Add(("ssl-verify-server-cert", null));
                    break;
            }

            return options;
        }

        options.Add(("ssl-mode", target.TlsMode switch
        {
            TlsMode.None => "DISABLED",
            TlsMode.Required => "REQUIRED",
            TlsMode.VerifyCa => "VERIFY_CA",
            TlsMode.VerifyFull => "VERIFY_IDENTITY",
            _ => "PREFERRED",
        }));
        if (target.TlsCaPath is not null && target.TlsMode != TlsMode.None)
        {
            options.Add(("ssl-ca", Quote(target.TlsCaPath)));
        }

        return options;
    }

    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var text = new StringBuilder(value.Length + 2);
        text.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\':
                    text.Append(@"\\");
                    break;
                case '"':
                    text.Append("\\\"");
                    break;
                case '\n':
                    text.Append(@"\n");
                    break;
                case '\r':
                    text.Append(@"\r");
                    break;
                case '\t':
                    text.Append(@"\t");
                    break;
                case '\b':
                    text.Append(@"\b");
                    break;
                default:
                    text.Append(ch);
                    break;
            }
        }

        return text.Append('"').ToString();
    }

    private static void Line(StringBuilder text, string name, string? value)
    {
        text.Append(name);
        if (value is not null)
        {
            text.Append('=').Append(value);
        }

        text.Append('\n');
    }
}

public sealed class ClientOptionFile : IDisposable
{
    internal ClientOptionFile(string path)
    {
        Path = path;
    }

    public string Path { get; }

    public string Argument => "--defaults-file=" + Path;

    public void Dispose()
    {
        try
        {
            File.Delete(Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = ex;
        }
    }
}

public sealed class ClientOptionFileFactory
{
    public const string Extension = ".cnf";
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);

    private readonly AppPaths _paths;
    private readonly IDataDirectoryHardening? _hardening;
    private readonly TimeProvider _time;

    public ClientOptionFileFactory(AppPaths paths, TimeProvider time, IDataDirectoryHardening? hardening = null)
    {
        _paths = paths;
        _time = time;
        _hardening = hardening;
    }

    public ClientOptionFile Create(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var hardening = _hardening
            ?? throw new EngineOperationException(
                EngineErrorCodes.PasswordUnavailable,
                "No platform service is available to create the owner-only option file that hands the password to the client tool.");

        var directory = _paths.TemporaryDirectory;
        if (!Directory.Exists(directory))
        {
            hardening.Apply(directory);
        }

        RemoveStaleFiles(directory);
        var path = System.IO.Path.Combine(directory, $"client-{Guid.NewGuid():N}{Extension}");
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        try
        {
            using var stream = hardening.CreatePrivateFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            new ClientOptionFile(path).Dispose();
            throw;
        }
        finally
        {
            Array.Clear(bytes);
        }

        return new ClientOptionFile(path);
    }

    private void RemoveStaleFiles(string directory)
    {
        var cutoff = _time.GetUtcNow() - StaleAfter;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "client-*" + Extension))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff.UtcDateTime)
                {
                    new ClientOptionFile(file).Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = ex;
        }
    }
}
