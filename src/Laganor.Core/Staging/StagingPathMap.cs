namespace Laganor.Core.Staging;

public sealed class StagingPathMap
{
    public const char WindowsSeparator = '\\';
    public const char UnixSeparator = '/';

    private static readonly char[] _anySeparator = [WindowsSeparator, UnixSeparator];

    public StagingPathMap(string agentDirectory, string? serverDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentDirectory);

        AgentDirectory = agentDirectory.Trim();
        IsMapped = !string.IsNullOrWhiteSpace(serverDirectory);
        ServerDirectory = IsMapped ? serverDirectory!.Trim() : AgentDirectory;
        ServerSeparator = IsMapped ? SeparatorOf(ServerDirectory) : Path.DirectorySeparatorChar;
    }

    public string AgentDirectory { get; }

    public string ServerDirectory { get; }

    public bool IsMapped { get; }

    public char ServerSeparator { get; }

    public string AgentPath(string fileName) => Path.Combine(AgentDirectory, ValidFileName(fileName));

    public string ServerPath(string fileName)
        => IsMapped ? CombineServerPath(ServerDirectory, ValidFileName(fileName)) : AgentPath(fileName);

    public string ToServerPath(string agentPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentPath);
        if (!IsMapped)
        {
            return agentPath;
        }

        var relative = Path.GetRelativePath(Path.GetFullPath(AgentDirectory), Path.GetFullPath(agentPath));
        var segments = relative.Split(_anySeparator, StringSplitOptions.RemoveEmptyEntries);
        if (Path.IsPathRooted(relative) || segments.Contains(".."))
        {
            throw new ArgumentException(
                "The path is outside the agent-side staging directory, so the database server's view of it is unknown.",
                nameof(agentPath));
        }

        return segments is [] or ["."]
            ? ServerDirectory
            : CombineServerPath(ServerDirectory, string.Join(ServerSeparator, segments));
    }

    public static char SeparatorOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (path.Contains(WindowsSeparator, StringComparison.Ordinal) || HasDriveLetter(path))
        {
            return WindowsSeparator;
        }

        return path.Contains(UnixSeparator, StringComparison.Ordinal) ? UnixSeparator : WindowsSeparator;
    }

    public static string CombineServerPath(string directory, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        var separator = SeparatorOf(directory);
        var name = relativePath.TrimStart(_anySeparator);
        var trimmed = directory.TrimEnd(_anySeparator);

        if (trimmed.Length == 0)
        {
            return separator + name;
        }

        return trimmed + separator + name;
    }

    private static bool HasDriveLetter(string path)
        => path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]);

    private static string ValidFileName(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (fileName.IndexOfAny(_anySeparator) >= 0 || fileName is "." or "..")
        {
            throw new ArgumentException("A plain file name without directory parts is required.", nameof(fileName));
        }

        return fileName;
    }
}
