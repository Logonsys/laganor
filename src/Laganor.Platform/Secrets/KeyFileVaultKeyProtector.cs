using System.Security.Cryptography;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Microsoft.Extensions.Options;

namespace Laganor.Platform.Secrets;

public sealed class KeyFileVaultKeyProtector : IVaultKeyProtector
{
    public const string PendingSuffix = KeyMaterialFiles.PendingSuffix;

    private const int MaxReadSize = 4096;

    private readonly IDataDirectoryHardening _hardening;

    public KeyFileVaultKeyProtector(AppPaths paths, IOptions<SecretVaultOptions> options, IDataDirectoryHardening hardening)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(hardening);

        var configured = options.Value.KeyFile;
        KeyFilePath = Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? paths.DefaultVaultKeyFile : configured.Trim());
        _hardening = hardening;
    }

    public string Id => VaultProtectorIds.KeyFile;

    public bool StoresKey => true;

    public bool IsAvailable => true;

    public string KeyFilePath { get; }

    public string PendingKeyFilePath => KeyFilePath + PendingSuffix;

    public bool HasKey(VaultKeySlot slot) => File.Exists(PathFor(slot));

    public VaultKey LoadKey(VaultKeySlot slot)
    {
        var path = PathFor(slot);
        if (!File.Exists(path))
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"The vault key file {path} does not exist.");
        }

        var report = _hardening.CheckPrivateFile(path);
        if (!report.IsHardened)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyInsecure,
                $"The vault key file {path} is accessible to others or not owned by this account ({string.Join(", ", report.Findings.Select(f => f.Code))}); it will not be used.");
        }

        var content = KeyMaterialFiles.Read(path, MaxReadSize);
        try
        {
            if (content.Length != VaultKey.Size)
            {
                throw new SecretVaultException(
                    SecretVaultErrors.KeyMalformed,
                    $"The vault key file {path} must hold exactly {VaultKey.Size} bytes.");
            }

            return VaultKey.FromBytes(content);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }
    }

    public void SavePendingKey(VaultKey key)
    {
        ArgumentNullException.ThrowIfNull(key);

        var raw = GC.AllocateUninitializedArray<byte>(VaultKey.Size, pinned: true);
        try
        {
            key.CopyTo(raw);
            KeyMaterialFiles.WriteAtomically(_hardening, PendingKeyFilePath, raw);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    public void PromotePendingKey() => KeyMaterialFiles.Promote(PendingKeyFilePath, KeyFilePath);

    public void DeletePendingKey() => KeyMaterialFiles.TryDelete(PendingKeyFilePath);

    private string PathFor(VaultKeySlot slot) => slot == VaultKeySlot.Current ? KeyFilePath : PendingKeyFilePath;
}
