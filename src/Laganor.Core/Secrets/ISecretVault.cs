using Laganor.Core.Crypto;
using Laganor.Core.Platform;

namespace Laganor.Core.Secrets;

public interface ISecretVault
{
    string VaultPath { get; }

    string ProtectorId { get; }

    VaultStatus Initialize(bool hardenExistingDirectory = false, IReadOnlyCollection<string>? additionalPrincipals = null);

    VaultStatus GetStatus();

    VaultStatus RotateKey();

    VaultStatus ChangeProtector(IVaultKeyProtector target);
}

public sealed record VaultStatus(
    string VaultPath,
    bool Exists,
    string ConfiguredProtectorId,
    string? ProtectorId,
    KeyId? VaultKeyId,
    int? FormatVersion,
    DateTimeOffset? CreatedUtc,
    DateTimeOffset? UpdatedUtc,
    int? SecretCount,
    bool PreviousCopyExists,
    HardeningReport Hardening,
    string? ErrorCode);
