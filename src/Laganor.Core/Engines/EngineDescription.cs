namespace Laganor.Core.Engines;

public enum SignInMode
{
    ServiceAccount,
    Password,
}

public sealed record EngineDescription
{
    public required string DisplayName { get; init; }

    public int? DefaultPort { get; init; }

    public IReadOnlyList<SignInMode> SignInModes { get; init; } = [SignInMode.Password];

    public bool SupportsEncryptionChoice { get; init; }

    public string? CertificateAuthoritySetting { get; init; }

    public bool CertificateAuthorityRequiredForVerification { get; init; }

    public string? DatabaseDetail { get; init; }

    public string? PasswordSignInLabel { get; init; }

    public string? PermissionsHint { get; init; }

    public int DisplayOrder { get; init; } = 1000;

    public bool Supports(SignInMode mode) => SignInModes.Contains(mode);
}

public sealed record ConnectionChoices
{
    public SignInMode SignIn { get; init; } = SignInMode.Password;

    public bool Encrypt { get; init; } = true;

    public bool AcceptUnverifiedCertificate { get; init; }

    public string? CertificateAuthorityPath { get; init; }
}
