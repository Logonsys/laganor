using System.Diagnostics.CodeAnalysis;

namespace Laganor.Core.Secrets.External;

public sealed record ExternalSecretReference(string SecretName, string SourceId, string Path, string? Field)
{
    public const int MaxPathLength = 1024;
    public const int MaxFieldLength = 256;

    public static bool IsValidPath([NotNullWhen(true)] string? path)
        => path is { Length: > 0 and <= MaxPathLength } && path.Trim().Length == path.Length && !path.Any(char.IsControl);

    public static bool IsValidField(string? field)
        => field is null || (field.Length is > 0 and <= MaxFieldLength && field.Trim().Length == field.Length && !field.Any(char.IsControl));

    public bool SameTarget(ExternalSecretReference other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(SourceId, other.SourceId, StringComparison.Ordinal)
            && string.Equals(Path, other.Path, StringComparison.Ordinal)
            && string.Equals(Field, other.Field, StringComparison.Ordinal);
    }
}

public static class ExternalSecretNames
{
    private static readonly string[] _internalNames = ["backup-keyring", "audit-chain-key", "tls-self-signed"];
    private static readonly string[] _internalPrefixes = ["totp-", SecretSourceSecretNames.Prefix];

    public static bool CanReference(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return !_internalNames.Contains(name, StringComparer.Ordinal)
            && !_internalPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));
    }
}

public interface IExternalSecretDirectory
{
    ExternalSecretReference? FindReference(string secretName);

    SecretSource? FindSource(string sourceId);

    IReadOnlyList<ExternalSecretReference> References();

    void SetReference(ExternalSecretReference reference);

    bool RemoveReference(string secretName);

    bool MoveReference(string fromSecretName, string toSecretName);
}

public sealed class NoExternalSecrets : IExternalSecretDirectory
{
    public ExternalSecretReference? FindReference(string secretName) => null;

    public SecretSource? FindSource(string sourceId) => null;

    public IReadOnlyList<ExternalSecretReference> References() => [];

    public void SetReference(ExternalSecretReference reference)
        => throw new InvalidOperationException("External secret sources are not available in this process.");

    public bool RemoveReference(string secretName) => false;

    public bool MoveReference(string fromSecretName, string toSecretName) => false;
}
