namespace Laganor.Core.Secrets;

public enum VaultKeySlot
{
    Current,
    Pending,
}

public static class VaultProtectorIds
{
    public const string Auto = "auto";
    public const string Environment = "env";
    public const string Systemd = "systemd";
    public const string Dpapi = "dpapi";
    public const string KeyFile = "keyfile";
    public const string AwsKms = "aws-kms";
    public const string AzureKeyVault = "azure-key-vault";
    public const string HashiCorpTransit = "hashicorp-transit";
    public const string GcpKms = "gcp-kms";
    public const int MaxLength = 32;

    public static IReadOnlyList<string> AutoOrder { get; } = [Environment, Systemd, Dpapi, KeyFile];

    public static IReadOnlyList<string> KeyManagementServices { get; } = [AwsKms, AzureKeyVault, HashiCorpTransit, GcpKms];

    public static IReadOnlyList<string> All { get; } = [.. AutoOrder, .. KeyManagementServices];

    public static bool IsValid(string? id)
        => SecretNames.IsValid(id) && id!.Length <= MaxLength;
}

public interface IVaultKeyProtector
{
    string Id { get; }

    bool StoresKey { get; }

    bool IsAvailable { get; }

    bool HasKey(VaultKeySlot slot);

    VaultKey LoadKey(VaultKeySlot slot);

    void SavePendingKey(VaultKey key);

    void PromotePendingKey();

    void DeletePendingKey();
}
