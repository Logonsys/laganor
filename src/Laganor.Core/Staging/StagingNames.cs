using System.Text.RegularExpressions;

namespace Laganor.Core.Staging;

public static partial class StagingNames
{
    public const string DefaultShareName = "laganor-staging";
    public const string WindowsServerRoot = @"C:\LaganorStaging";
    public const string LinuxMountRoot = "/mnt/laganor-staging";
    public const string ContainerServerRoot = "/var/opt/laganor-staging";
    public const int MaxAccountLength = 256;
    public const int MaxPathLength = 1024;

    public static readonly string UncSlashes = new('/', 2);

    public static bool IsValidWindowsAccount(string? account)
        => account is { Length: > 0 and <= MaxAccountLength } && WindowsAccountPattern().IsMatch(account);

    public static bool IsValidUnixAccount(string? account)
        => account is { Length: > 0 and <= 64 } && UnixAccountPattern().IsMatch(account);

    public static bool IsValidShareName(string? share)
        => share is { Length: > 0 and <= 80 } && SharePattern().IsMatch(share);

    public static bool IsValidWindowsPath(string? path)
    {
        if (path is not { Length: > 2 and <= MaxPathLength } || HasControl(path) || path.IndexOfAny(['"', '*', '?', '<', '>', '|', '`']) >= 0)
        {
            return false;
        }

        var rooted = (char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\') || path.StartsWith(@"\\", StringComparison.Ordinal);
        return rooted && !path.Split('\\').Contains("..") && path.IndexOf(':', 2) < 0;
    }

    public static bool IsSystemWindowsFolder(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!(char.IsAsciiLetter(path[0]) && path.Length > 2 && path[1] == ':'))
        {
            return true;
        }

        var parts = path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(p => p != ".").ToArray();
        if (parts.Length == 0)
        {
            return true;
        }

        var first = parts[0];
        return _systemFolders.Contains(first, StringComparer.OrdinalIgnoreCase)
               || (string.Equals(first, "Users", StringComparison.OrdinalIgnoreCase) && parts.Length <= 2);
    }

    private static readonly string[] _systemFolders = ["Windows", "Program Files", "Program Files (x86)", "ProgramData", "Recovery", "System Volume Information", "$Recycle.Bin"];

    public static bool IsValidUnixPath(string? path)
        => path is { Length: > 1 and <= MaxPathLength } && path[0] == '/' && !HasControl(path) && !path.Split('/').Contains("..");

    public static void RequireWindowsAccount(string? account)
    {
        if (!IsValidWindowsAccount(account))
        {
            throw new StagingFixException(StagingFixCodes.InvalidName, "The account name contains characters that cannot be used in a permission entry.");
        }
    }

    public static void RequireUnixAccount(string? account)
    {
        if (!IsValidUnixAccount(account))
        {
            throw new StagingFixException(StagingFixCodes.InvalidName, "The account name is not a valid user name or user id.");
        }
    }

    public static void RequireShareName(string? share)
    {
        if (!IsValidShareName(share))
        {
            throw new StagingFixException(StagingFixCodes.InvalidName, "The share name is not valid.");
        }
    }

    public static void RequirePath(string? path, bool windows)
    {
        if (!(windows ? IsValidWindowsPath(path) : IsValidUnixPath(path)))
        {
            throw new StagingFixException(StagingFixCodes.InvalidName, "The folder path is not a valid absolute path.");
        }
    }

    private static bool HasControl(string value) => value.Any(char.IsControl);

    [GeneratedRegex(@"^([A-Za-z0-9 ._$-]{1,128}(\\[A-Za-z0-9 ._$@-]{1,128})?|[A-Za-z0-9._$-]{1,128}@[A-Za-z0-9-]{1,63}(\.[A-Za-z0-9-]{1,63}){0,8})$", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsAccountPattern();

    [GeneratedRegex(@"^([a-z_][a-z0-9_-]{0,31}\$?|[0-9]{1,10})$", RegexOptions.CultureInvariant)]
    private static partial Regex UnixAccountPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$", RegexOptions.CultureInvariant)]
    private static partial Regex SharePattern();
}

public static class StagingFixCodes
{
    public const string InvalidName = "staging.invalid-name";
    public const string SystemFolder = "staging.system-folder";
    public const string PrivilegeRequired = "staging.fix-privilege-required";
    public const string ShareNameTaken = "staging.share-name-taken";
    public const string AccountNotFound = "staging.account-not-found";
    public const string ToolMissing = "staging.tool-missing";
    public const string CommandFailed = "staging.command-failed";
    public const string NotApplicable = "staging.fix-not-applicable";
    public const string NothingToFix = "staging.nothing-to-fix";
}

public sealed class StagingFixException : Exception
{
    public StagingFixException()
    {
    }

    public StagingFixException(string message)
        : base(message)
    {
    }

    public StagingFixException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public StagingFixException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; } = StagingFixCodes.CommandFailed;

    public IReadOnlyList<string> Completed { get; init; } = [];

    public IReadOnlyList<string> Undo { get; init; } = [];
}
