using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Laganor.Engines.MySql;

public enum ToolKind
{
    Dump,
    Client,
    BinaryLog,
}

public enum ToolSource
{
    Configured,
    WellKnown,
    SearchPath,
}

public sealed record ClientToolIdentity(string Path, ServerProduct Product, ServerVersion Version, ToolSource Source, string VersionLine);

public sealed record ToolCandidateRejection(string Path, string Reason);

public sealed record ToolSelection(
    ClientToolIdentity? Tool,
    string? FailureName,
    IReadOnlyList<ToolCandidateRejection> Rejected,
    IReadOnlyList<string> Searched)
{
    public bool Found => Tool is not null;
}

public static partial class ClientToolIdentification
{
    public static bool TryParse(string path, string versionOutput, ToolSource source, out ClientToolIdentity? identity)
    {
        identity = null;
        var line = (versionOutput ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Contains("Ver ", StringComparison.Ordinal) || l.Contains(" from ", StringComparison.Ordinal));
        if (line is null)
        {
            return false;
        }

        if (line.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
        {
            var match = MariaDbVersion().Match(line);
            if (!match.Success || !ServerVersion.TryParse(match.Groups["v"].Value, out var mariaDb))
            {
                return false;
            }

            identity = new ClientToolIdentity(path, ServerProduct.MariaDb, mariaDb, source, line);
            return true;
        }

        var distrib = MySqlDistribVersion().Match(line);
        var ver = distrib.Success ? distrib : MySqlVersion().Match(line);
        if (!ver.Success || !ServerVersion.TryParse(ver.Groups["v"].Value, out var mySql))
        {
            return false;
        }

        var product = line.Contains("Percona", StringComparison.OrdinalIgnoreCase) ? ServerProduct.Percona : ServerProduct.MySql;
        identity = new ClientToolIdentity(path, product, mySql, source, line);
        return true;
    }

    [GeneratedRegex(@"(?<v>\d+\.\d+\.\d+)-MariaDB", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex MariaDbVersion();

    [GeneratedRegex(@"Distrib (?<v>\d+\.\d+\.\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex MySqlDistribVersion();

    [GeneratedRegex(@"Ver (?<v>\d+\.\d+\.\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex MySqlVersion();
}

public static class ToolCompatibility
{
    public static readonly ServerVersion MinimumMySqlToolVersion = new(8, 0, 0);

    public static string? RejectionOf(EngineFlavor flavor, ClientToolIdentity tool, ServerVersion server)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(tool);

        if (!flavor.Accepts(tool.Product))
        {
            return MySqlErrorNames.ToolWrongProduct;
        }

        if (!flavor.IsMariaDb && tool.Version < MinimumMySqlToolVersion)
        {
            return MySqlErrorNames.ToolIncompatible;
        }

        return tool.Version.Series < server.Series ? MySqlErrorNames.ToolIncompatible : null;
    }

    public static ToolSelection Select(
        EngineFlavor flavor,
        IReadOnlyList<ClientToolIdentity> candidates,
        ServerVersion server,
        IReadOnlyList<string> searched,
        IReadOnlyList<ToolCandidateRejection>? unidentified = null)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(candidates);

        var rejected = new List<ToolCandidateRejection>(unidentified ?? []);
        var compatible = new List<ClientToolIdentity>();
        var reasons = new List<string>();
        foreach (var candidate in candidates)
        {
            var reason = RejectionOf(flavor, candidate, server);
            if (reason is null)
            {
                compatible.Add(candidate);
            }
            else
            {
                reasons.Add(reason);
                rejected.Add(new ToolCandidateRejection(
                    candidate.Path,
                    $"{reason}: {candidate.Product.DisplayName()} {candidate.Version} for a {flavor.ProductName} {server} server"));
            }
        }

        var best = compatible
            .OrderBy(c => c.Source)
            .ThenBy(c => c.Version.SameSeries(server) ? 0 : 1)
            .ThenBy(c => c.Version.Series)
            .ThenByDescending(c => c.Version)
            .FirstOrDefault();
        if (best is not null)
        {
            return new ToolSelection(best, null, rejected, searched);
        }

        var failure = reasons.Count == 0
            ? MySqlErrorNames.ToolNotFound
            : reasons.Contains(MySqlErrorNames.ToolIncompatible) ? MySqlErrorNames.ToolIncompatible : MySqlErrorNames.ToolWrongProduct;
        return new ToolSelection(null, failure, rejected, searched);
    }
}

public interface IClientToolLocator
{
    Task<ToolSelection> LocateAsync(
        EngineFlavor flavor,
        ToolKind kind,
        string? configuredDirectory,
        ServerVersion serverVersion,
        CancellationToken cancellationToken = default);
}

public sealed class ClientToolLocator : IClientToolLocator
{
    public const int ConfiguredSearchDepth = 3;

    private static readonly TimeSpan _identifyTimeout = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, (DateTime Written, string Output)> _versions = new(StringComparer.Ordinal);
    private readonly Func<string?> _searchPath;
    private readonly Func<EngineFlavor, IReadOnlyList<string>> _wellKnown;

    public ClientToolLocator()
        : this(() => Environment.GetEnvironmentVariable("PATH"))
    {
    }

    internal ClientToolLocator(Func<string?> searchPath, Func<EngineFlavor, IReadOnlyList<string>>? wellKnown = null)
    {
        _searchPath = searchPath;
        _wellKnown = wellKnown ?? WellKnownDirectories;
    }

    public static IReadOnlyList<string> WellKnownDirectories(EngineFlavor flavor)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        var directories = new List<string>();
        foreach (var programFiles in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            if (string.IsNullOrEmpty(programFiles))
            {
                continue;
            }

            var vendor = flavor.IsMariaDb ? programFiles : Path.Combine(programFiles, "MySQL");
            var pattern = flavor.IsMariaDb ? "MariaDB *" : "MySQL Server *";
            directories.AddRange(SubdirectoriesOf(vendor, pattern).Select(d => Path.Combine(d, "bin")));
        }

        directories.AddRange(flavor.IsMariaDb
            ? ["/usr/bin", "/usr/local/bin", "/usr/local/mariadb/bin", "/opt/homebrew/opt/mariadb/bin", "/usr/local/opt/mariadb/bin"]
            : ["/usr/bin", "/usr/local/bin", "/usr/local/mysql/bin", "/opt/homebrew/opt/mysql-client/bin", "/usr/local/opt/mysql-client/bin"]);
        foreach (var root in flavor.IsMariaDb ? new[] { "/opt/mariadb", "/usr/local/mariadb" } : ["/opt/mysql", "/usr/local/mysql"])
        {
            directories.AddRange(SubdirectoriesOf(root, "*").Select(d => Path.Combine(d, "bin")));
        }

        return directories;
    }

    public static IReadOnlyList<string> ConfiguredDirectories(string configuredDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuredDirectory);
        var found = new List<string>();
        var frontier = new List<string> { configuredDirectory.Trim() };
        for (var depth = 0; depth <= ConfiguredSearchDepth && frontier.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var directory in frontier.Where(Directory.Exists))
            {
                found.Add(directory);
                next.AddRange(SubdirectoriesOf(directory, "*"));
            }

            frontier = next;
        }

        return found;
    }

    public async Task<ToolSelection> LocateAsync(
        EngineFlavor flavor,
        ToolKind kind,
        string? configuredDirectory,
        ServerVersion serverVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flavor);

        var names = flavor.ToolNames(kind);
        var sources = new List<(ToolSource Source, string Directory)>();
        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            sources.AddRange(ConfiguredDirectories(configuredDirectory).Select(d => (ToolSource.Configured, d)));
            if (!Directory.Exists(configuredDirectory))
            {
                sources.Add((ToolSource.Configured, configuredDirectory.Trim()));
            }
        }

        sources.AddRange(_wellKnown(flavor).Select(d => (ToolSource.WellKnown, d)));
        sources.AddRange((_searchPath() ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => (ToolSource.SearchPath, d)));

        var searched = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identified = new List<ClientToolIdentity>();
        var unidentified = new List<ToolCandidateRejection>();
        foreach (var (source, directory) in sources)
        {
            if (!seen.Add(SafeFullPath(directory)))
            {
                continue;
            }

            searched.Add(directory);
            foreach (var path in ExecutablesIn(directory, names))
            {
                var output = await VersionOutputAsync(path, cancellationToken).ConfigureAwait(false);
                if (output is not null && ClientToolIdentification.TryParse(path, output, source, out var identity))
                {
                    identified.Add(identity!);
                }
                else
                {
                    unidentified.Add(new ToolCandidateRejection(path, "the version could not be read"));
                }
            }
        }

        return ToolCompatibility.Select(flavor, identified, serverVersion, searched, unidentified);
    }

    private static IEnumerable<string> ExecutablesIn(string directory, IReadOnlyList<string> names)
    {
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        foreach (var name in names)
        {
            foreach (var fileName in new[] { name, name + ".exe" })
            {
                var path = Path.Combine(directory, fileName);
                if (File.Exists(path))
                {
                    yield return Path.GetFullPath(path);
                    break;
                }
            }
        }
    }

    private async Task<string?> VersionOutputAsync(string path, CancellationToken cancellationToken)
    {
        DateTime written;
        try
        {
            written = File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (_versions.TryGetValue(path, out var cached) && cached.Written == written)
        {
            return cached.Output;
        }

        var result = await ToolProcess.CaptureAsync(path, ["--version"], _identifyTimeout, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            return null;
        }

        _versions[path] = (written, result);
        return result;
    }

    private static string SafeFullPath(string directory)
    {
        try
        {
            return Path.GetFullPath(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return directory;
        }
    }

    private static IEnumerable<string> SubdirectoriesOf(string directory, string pattern)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.GetDirectories(directory, pattern).Order(StringComparer.Ordinal)
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
