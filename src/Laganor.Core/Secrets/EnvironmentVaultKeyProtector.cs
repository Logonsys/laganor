using Laganor.Core.Platform;

namespace Laganor.Core.Secrets;

public sealed class EnvironmentVaultKeyProtector : IVaultKeyProtector
{
    public const string KeyVariable = "LAGANOR_VAULT_KEY";
    public const string KeyFileVariable = "LAGANOR_VAULT_KEY_FILE";

    private readonly IEnvironmentVariables _environment;

    public EnvironmentVaultKeyProtector(IEnvironmentVariables environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        _environment = environment;
    }

    public string Id => VaultProtectorIds.Environment;

    public bool StoresKey => false;

    public bool IsAvailable => IsSet(KeyVariable) || IsSet(KeyFileVariable);

    public bool HasKey(VaultKeySlot slot) => slot == VaultKeySlot.Current && IsAvailable;

    public VaultKey LoadKey(VaultKeySlot slot)
    {
        ExternalProtector.RequireCurrent(slot, Id);
        var text = _environment.GetVariable(KeyVariable);
        var file = _environment.GetVariable(KeyFileVariable);
        if (!string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(file))
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeySourcesConflict,
                $"Both {KeyVariable} and {KeyFileVariable} are set; set only one of them.");
        }

        if (!string.IsNullOrEmpty(text))
        {
            return ExternalVaultKey.FromBase64Text(text, KeyVariable);
        }

        if (!string.IsNullOrEmpty(file))
        {
            return ExternalVaultKey.FromBase64File(file, KeyFileVariable);
        }

        throw new SecretVaultException(
            SecretVaultErrors.KeyUnavailable,
            $"The env vault key protector needs {KeyVariable} or {KeyFileVariable}, and neither is set.");
    }

    public void SavePendingKey(VaultKey key) => throw ExternalProtector.CannotStore(Id);

    public void PromotePendingKey() => throw ExternalProtector.CannotStore(Id);

    public void DeletePendingKey()
    {
    }

    private bool IsSet(string name) => !string.IsNullOrEmpty(_environment.GetVariable(name));
}

internal static class ExternalProtector
{
    public static void RequireCurrent(VaultKeySlot slot, string id)
    {
        if (slot != VaultKeySlot.Current)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"The {id} vault key protector has no pending key; its key is supplied from outside Laganor.");
        }
    }

    public static SecretVaultException CannotStore(string id)
        => new(
            SecretVaultErrors.RotationUnsupported,
            $"The {id} vault key protector cannot store a new key; its key is supplied from outside Laganor.");
}
