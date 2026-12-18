using Laganor.Core.Preflight;

namespace Laganor.Core.Platform;

public interface IDataDirectoryHardening
{
    void CreateRoot(string directory);

    void Apply(string directory, IReadOnlyCollection<string>? additionalPrincipals = null);

    HardeningReport Check(string directory, IReadOnlyCollection<string>? additionalPrincipals = null);

    HardeningReport CheckPrivateFile(string path, IReadOnlyCollection<string>? additionalPrincipals = null);

    FileStream CreatePrivateFile(string path, FileMode mode, FileAccess access, FileShare share);

    void AllowWrite(string path, IReadOnlyCollection<string> principals)
    {
    }
}

public static class HardeningFindings
{
    public const string PathMissing = "core.hardening-path-missing";
    public const string InheritsPermissions = "core.hardening-inherits-permissions";
    public const string OtherAccountsHaveAccess = "core.hardening-other-accounts-have-access";
    public const string ModeTooOpen = "core.hardening-mode-too-open";
    public const string WrongOwner = "core.hardening-wrong-owner";
    public const string CheckFailed = "core.hardening-check-failed";

    public const string PathArgument = "path";
    public const string AccountsArgument = "accounts";
    public const string ModeArgument = "mode";
    public const string OwnerArgument = "owner";
    public const string ExpectedOwnerArgument = "expectedOwner";
    public const string ReasonArgument = "reason";
}

public static class DataDirectoryErrors
{
    public const string Unspecified = "core.data-directory-failed";
    public const string ForeignOwner = "core.private-directory-foreign-owner";
    public const string Inaccessible = "core.data-directory-inaccessible";
}

public sealed class DataDirectoryException : Exception
{
    public DataDirectoryException()
    {
    }

    public DataDirectoryException(string message)
        : base(message)
    {
    }

    public DataDirectoryException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public DataDirectoryException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    public string Code { get; } = DataDirectoryErrors.Unspecified;
}

public sealed record HardeningFinding(string Code, IReadOnlyDictionary<string, string> Arguments)
{
    public static HardeningFinding Create(string code, params (string Name, string Value)[] arguments)
        => new(code, arguments.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal));
}

public sealed record HardeningReport(string Path, IReadOnlyList<HardeningFinding> Findings)
{
    public bool IsHardened => Findings.Count == 0;

    public CheckStatus Status => IsHardened ? CheckStatus.Ok : CheckStatus.Warning;

    public static HardeningReport Hardened(string path) => new(path, []);
}
