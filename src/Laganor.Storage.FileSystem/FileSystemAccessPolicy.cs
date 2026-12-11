using System.Text;
using Laganor.Core.Storage;

namespace Laganor.Storage.FileSystem;

public static class FileSystemAccessPolicy
{
    public const string AccountPlaceholder = "<service-account>";
    public const string NoteWindows = "filesystem.policy-windows";
    public const string NotePosix = "filesystem.policy-posix";
    public const string NoteShare = "filesystem.policy-share";

    public static bool IsWindowsPath(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return root.StartsWith(@"\\", StringComparison.Ordinal)
               || (root.Length >= 3 && char.IsAsciiLetter(root[0]) && root[1] == ':' && root[2] is '\\' or '/');
    }

    public static StorageAccessPolicy Describe(string root, string? account)
    {
        ArgumentNullException.ThrowIfNull(root);
        var who = string.IsNullOrWhiteSpace(account) ? AccountPlaceholder : account.Trim();
        var text = new StringBuilder();
        if (IsWindowsPath(root))
        {
            var path = root.TrimEnd('\\', '/');
            text.Append("icacls ").Append(Quote(path)).Append(" /inheritance:r")
                .Append(" /grant:r ").Append(Quote("NT AUTHORITY\\SYSTEM:(OI)(CI)F"))
                .Append(' ').Append(Quote("BUILTIN\\Administrators:(OI)(CI)F"))
                .Append(' ').Append(Quote(who + ":(OI)(CI)M"))
                .Append('\n');
            List<string> notes = [NoteWindows];
            if (root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                notes.Add(NoteShare);
            }

            return new StorageAccessPolicy("text/plain", "laganor-folder-access.txt", text.ToString())
            {
                Scope = path,
                Notes = notes,
            };
        }

        var posix = root.Length > 1 ? root.TrimEnd('/') : root;
        text.Append("chown ").Append(PosixQuote(who)).Append(' ').Append(PosixQuote(posix)).Append('\n');
        text.Append("chmod 0700 ").Append(PosixQuote(posix)).Append('\n');
        return new StorageAccessPolicy("text/plain", "laganor-folder-access.sh", text.ToString())
        {
            Scope = posix,
            Notes = [NotePosix],
        };
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "", StringComparison.Ordinal) + "\"";

    private static string PosixQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
