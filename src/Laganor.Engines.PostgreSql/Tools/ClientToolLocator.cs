using System.Collections.Concurrent;
using Laganor.Core.Platform;

namespace Laganor.Engines.PostgreSql.Tools;

public interface IClientToolLocator
{
    Task<IReadOnlyList<ClientToolSet>> DiscoverAsync(IReadOnlyList<string> configuredPaths, CancellationToken cancellationToken = default);

    Task<ToolSelection> SelectAsync(IReadOnlyList<string> configuredPaths, int requiredMajor, CancellationToken cancellationToken = default);
}

public sealed record VersionedRoot(string Directory, string Prefix);

public sealed record ClientToolSearchRoots
{
    public IReadOnlyList<VersionedRoot> VersionedRoots { get; init; } = [];

    public IReadOnlyList<string> FixedDirectories { get; init; } = [];

    public static ClientToolSearchRoots Default { get; } = CreateDefault();

    private static ClientToolSearchRoots CreateDefault()
    {
        var roots = new List<VersionedRoot>();
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData })
        {
            var basePath = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
            if (!string.IsNullOrEmpty(basePath))
            {
                roots.Add(new VersionedRoot(Path.Combine(basePath, "PostgreSQL"), ""));
                roots.Add(new VersionedRoot(Path.Combine(basePath, "Programs", "PostgreSQL"), ""));
            }
        }

        roots.AddRange(
        [
            new VersionedRoot("/usr/lib/postgresql", ""),
            new VersionedRoot("/usr/libexec", "postgresql"),
            new VersionedRoot("/usr", "pgsql-"),
            new VersionedRoot("/opt/homebrew/opt", "postgresql@"),
            new VersionedRoot("/usr/local/opt", "postgresql@"),
            new VersionedRoot("/Applications/Postgres.app/Contents/Versions", ""),
        ]);
        return new ClientToolSearchRoots
        {
            VersionedRoots = roots,
            FixedDirectories = ["/usr/local/pgsql/bin"],
        };
    }
}

public sealed class ClientToolLocator : IClientToolLocator
{
    public const string PathVariable = "PATH";
    public static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(30);

    private static readonly string[] _binarySubdirectories = ["bin", Path.Combine("pgsql", "bin"), ""];

    private readonly IToolProcessRunner _runner;
    private readonly IEnvironmentVariables _environment;
    private readonly ClientToolSearchRoots _roots;
    private readonly ConcurrentDictionary<string, (DateTime Stamp, ToolVersion? Version)> _versions = new(StringComparer.Ordinal);

    public ClientToolLocator(IToolProcessRunner runner, IEnvironmentVariables environment, ClientToolSearchRoots? roots = null)
    {
        _runner = runner;
        _environment = environment;
        _roots = roots ?? ClientToolSearchRoots.Default;
    }

    public async Task<IReadOnlyList<ClientToolSet>> DiscoverAsync(
        IReadOnlyList<string> configuredPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuredPaths);

        var found = new List<ClientToolSet>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (directory, source) in CandidateDirectories(configuredPaths))
        {
            string full;
            try
            {
                full = Path.GetFullPath(directory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!seen.Add(full) || FindTools(full) is not { } paths)
            {
                continue;
            }

            var version = await ReadVersionAsync(paths[ClientTool.PgDump], cancellationToken).ConfigureAwait(false);
            if (version is not null)
            {
                found.Add(new ClientToolSet(full, version, source) { Paths = paths });
            }
        }

        return found;
    }

    public async Task<ToolSelection> SelectAsync(
        IReadOnlyList<string> configuredPaths,
        int requiredMajor,
        CancellationToken cancellationToken = default)
    {
        var installed = await DiscoverAsync(configuredPaths, cancellationToken).ConfigureAwait(false);
        return Select(installed, requiredMajor);
    }

    public static ToolSelection Select(IReadOnlyList<ClientToolSet> installed, int requiredMajor)
    {
        ArgumentNullException.ThrowIfNull(installed);
        var selected = installed
            .Where(t => t.IsCompatibleWith(requiredMajor))
            .OrderBy(t => t.Version.Major)
            .ThenBy(t => t.Source)
            .ThenByDescending(t => t.Version.Minor)
            .FirstOrDefault();
        return new ToolSelection(selected, installed, requiredMajor);
    }

    public static IReadOnlyDictionary<ClientTool, string>? FindTools(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        var paths = new Dictionary<ClientTool, string>();
        foreach (var tool in ClientToolSet.RequiredTools)
        {
            if (Executable(directory, tool) is not { } path)
            {
                return null;
            }

            paths[tool] = path;
        }

        foreach (var tool in ClientToolSet.PhysicalBackupTools.Concat(ClientToolSet.ServerTools))
        {
            if (Executable(directory, tool) is { } path)
            {
                paths[tool] = path;
            }
        }

        return paths;
    }

    private static string? Executable(string directory, ClientTool tool)
    {
        var name = ClientToolSet.ExecutableName(tool);
        return new[] { name + ".exe", name }
            .Select(candidate => Path.Combine(directory, candidate))
            .FirstOrDefault(File.Exists);
    }

    internal IEnumerable<(string Directory, ClientToolSource Source)> CandidateDirectories(IReadOnlyList<string> configuredPaths)
    {
        foreach (var configured in configuredPaths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            yield return (configured, ClientToolSource.Configured);
            foreach (var directory in BinaryDirectories(configured, prefix: null))
            {
                yield return (directory, ClientToolSource.Configured);
            }
        }

        foreach (var root in _roots.VersionedRoots)
        {
            foreach (var directory in BinaryDirectories(root.Directory, root.Prefix))
            {
                yield return (directory, ClientToolSource.WellKnown);
            }
        }

        foreach (var directory in _roots.FixedDirectories)
        {
            yield return (directory, ClientToolSource.WellKnown);
        }

        var path = _environment.GetVariable(PathVariable);
        if (!string.IsNullOrEmpty(path))
        {
            foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                yield return (entry.Trim('"'), ClientToolSource.Path);
            }
        }
    }

    private static IEnumerable<string> BinaryDirectories(string root, string? prefix)
    {
        string[] children;
        try
        {
            if (!Directory.Exists(root))
            {
                yield break;
            }

            children = Directory.GetDirectories(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            yield break;
        }

        foreach (var child in children.Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(child);
            if (prefix is not null && !IsVersionedName(name, prefix))
            {
                continue;
            }

            foreach (var subdirectory in _binarySubdirectories)
            {
                yield return subdirectory.Length == 0 ? child : Path.Combine(child, subdirectory);
            }
        }
    }

    internal static bool IsVersionedName(string name, string prefix)
    {
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
               && name.Length > prefix.Length
               && char.IsAsciiDigit(name[prefix.Length]);
    }

    private async Task<ToolVersion?> ReadVersionAsync(string pgDump, CancellationToken cancellationToken)
    {
        DateTime stamp;
        try
        {
            stamp = File.GetLastWriteTimeUtc(pgDump);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (_versions.TryGetValue(pgDump, out var cached) && cached.Stamp == stamp)
        {
            return cached.Version;
        }

        var output = new List<string>();
        ToolVersion? version = null;
        try
        {
            var result = await _runner.RunAsync(
                new ToolInvocation(pgDump, ["--version"])
                {
                    Timeout = VersionTimeout,
                    StandardOutputLine = line =>
                    {
                        lock (output)
                        {
                            output.Add(line);
                        }
                    },
                },
                cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                lock (output)
                {
                    version = ToolVersion.TryParse(string.Join('\n', output), out var parsed) ? parsed : null;
                }
            }
        }
        catch (Laganor.Core.Engines.EngineOperationException)
        {
            version = null;
        }

        _versions[pgDump] = (stamp, version);
        return version;
    }
}
