using Laganor.Core.Platform;

namespace Laganor.Core.Secrets;

public sealed class SystemdCredentialVaultKeyProtector : IVaultKeyProtector
{
    public const string CredentialsDirectoryVariable = "CREDENTIALS_DIRECTORY";
    public const string CredentialName = "laganor-vault-key";

    private readonly IEnvironmentVariables _environment;

    public SystemdCredentialVaultKeyProtector(IEnvironmentVariables environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        _environment = environment;
    }

    public string Id => VaultProtectorIds.Systemd;

    public bool StoresKey => false;

    public bool IsAvailable => CredentialPath() is { } path && File.Exists(path);

    public bool HasKey(VaultKeySlot slot) => slot == VaultKeySlot.Current && IsAvailable;

    public VaultKey LoadKey(VaultKeySlot slot)
    {
        ExternalProtector.RequireCurrent(slot, Id);
        var path = CredentialPath()
            ?? throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"{CredentialsDirectoryVariable} is not set; the service unit must load the credential {CredentialName}.");
        return ExternalVaultKey.FromBase64File(path, $"the systemd credential {CredentialName}");
    }

    public void SavePendingKey(VaultKey key) => throw ExternalProtector.CannotStore(Id);

    public void PromotePendingKey() => throw ExternalProtector.CannotStore(Id);

    public void DeletePendingKey()
    {
    }

    private string? CredentialPath()
    {
        var directory = _environment.GetVariable(CredentialsDirectoryVariable);
        return string.IsNullOrWhiteSpace(directory) ? null : Path.Combine(directory, CredentialName);
    }
}
