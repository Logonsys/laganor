namespace Laganor.Persistence;

public static class SecretLikeNames
{
    public const string ReferenceSuffix = "SecretName";
    public const string ReferenceColumnSuffix = "secret_name";

    private static readonly string[] _markers =
    [
        "password",
        "passwd",
        "pwd",
        "secret",
        "token",
        "apikey",
        "api_key",
        "privatekey",
        "private_key",
        "credential",
        "passphrase",
    ];

    public static bool LooksLikeSecretValue(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (name.EndsWith(ReferenceSuffix, StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(ReferenceColumnSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var compact = name.Replace("-", "", StringComparison.Ordinal);
        return _markers.Any(m => compact.Contains(m, StringComparison.OrdinalIgnoreCase));
    }
}
