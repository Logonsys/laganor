using System.Globalization;
using System.Text;
using Laganor.Core;
using Laganor.Core.Engines;
using Laganor.Core.Platform;

namespace Laganor.Engines.PostgreSql.Tools;

public sealed class ToolConnectionFiles : IDisposable
{
    public const string ServiceName = "laganor";
    public const string ServiceFileVariable = "PGSERVICEFILE";
    public const string ServiceVariable = "PGSERVICE";
    public const string PassFileVariable = "PGPASSFILE";
    public const string FilePrefix = "laganor-pg-";

    private readonly string _serviceFile;
    private readonly string _passFile;

    private ToolConnectionFiles(string serviceFile, string passFile, IReadOnlyDictionary<string, string> environment)
    {
        _serviceFile = serviceFile;
        _passFile = passFile;
        Environment = environment;
    }

    public IReadOnlyDictionary<string, string> Environment { get; }

    public static ToolConnectionFiles Create(
        PostgreSqlConnectionParameters parameters,
        IDataDirectoryHardening hardening,
        string? temporaryDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(hardening);

        var directory = temporaryDirectory ?? Path.GetTempPath();
        var stem = FilePrefix + Guid.NewGuid().ToString("N");
        var serviceFile = Path.Combine(directory, stem + ".service");
        var passFile = Path.Combine(directory, stem + ".pass");
        var service = ServiceFileContent(parameters);
        var pass = PassFileContent(parameters.Password);
        try
        {
            Write(hardening, serviceFile, service);
            Write(hardening, passFile, pass);
        }
        catch
        {
            TryDelete(serviceFile);
            TryDelete(passFile);
            throw;
        }

        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ServiceFileVariable] = serviceFile,
            [ServiceVariable] = ServiceName,
            [PassFileVariable] = passFile,
            ["LC_ALL"] = "C",
            ["LC_MESSAGES"] = "C",
            ["LANGUAGE"] = "C",
        };
        return new ToolConnectionFiles(serviceFile, passFile, environment);
    }

    public static string ServiceFileContent(PostgreSqlConnectionParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var builder = new StringBuilder();
        builder.Append('[').Append(ServiceName).Append("]\n");
        Line(builder, "host", parameters.Host);
        Line(builder, "port", parameters.Port.ToString(CultureInfo.InvariantCulture));
        Line(builder, "user", parameters.UserName);
        Line(builder, "dbname", parameters.Database);
        Line(builder, "sslmode", PostgreSqlSettings.FormatSslMode(parameters.SslMode));
        if (parameters.SslMode is PostgreSqlSslMode.VerifyCa or PostgreSqlSslMode.VerifyFull
            && !string.IsNullOrWhiteSpace(parameters.RootCertificatePath))
        {
            Line(builder, "sslrootcert", Path.GetFullPath(parameters.RootCertificatePath));
        }

        if (parameters.ConnectTimeoutSeconds > 0)
        {
            Line(builder, "connect_timeout", parameters.ConnectTimeoutSeconds.ToString(CultureInfo.InvariantCulture));
        }

        Line(builder, "application_name", ProductInfo.Name);
        return builder.ToString();
    }

    public static string PassFileContent(string? password)
    {
        if (password is null)
        {
            return "";
        }

        RequireSingleLine("password", password, allowEdgeWhitespace: true);
        var escaped = password.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(":", "\\:", StringComparison.Ordinal);
        return "*:*:*:*:" + escaped + "\n";
    }

    public static void RequireSingleLine(string name, string value, bool allowEdgeWhitespace = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\n', StringComparison.Ordinal) || value.Contains('\r', StringComparison.Ordinal) || value.Contains('\0', StringComparison.Ordinal))
        {
            throw new EngineOperationException(
                PostgreSqlErrorCodes.UnsupportedValue,
                $"The PostgreSQL connection {name} contains a line break or NUL character, which the client tools cannot accept.");
        }

        if (!allowEdgeWhitespace && value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])))
        {
            throw new EngineOperationException(
                PostgreSqlErrorCodes.UnsupportedValue,
                $"The PostgreSQL connection {name} starts or ends with white space, which the client tools cannot accept.");
        }
    }

    public void Dispose()
    {
        TryDelete(_serviceFile);
        TryDelete(_passFile);
    }

    private static void Line(StringBuilder builder, string key, string value)
    {
        RequireSingleLine(key, value);
        builder.Append(key).Append('=').Append(value).Append('\n');
    }

    private static void Write(IDataDirectoryHardening hardening, string path, string content)
    {
        using var stream = hardening.CreatePrivateFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
