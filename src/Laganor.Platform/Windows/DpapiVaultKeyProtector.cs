using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;

namespace Laganor.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed class DpapiVaultKeyProtector : IVaultKeyProtector
{
    public const string BlobSuffix = ".dpapi";
    public const string PendingSuffix = KeyMaterialFiles.PendingSuffix;
    public const int EntropySize = 32;
    public const byte FormatVersion = 1;

    private const int MaxBlobFileSize = 64 * 1024;
    private const int VersionOffset = 4;
    private const int EntropyLengthOffset = 5;
    private const int EntropyOffset = 6;
    private const int BlobLengthOffset = EntropyOffset + EntropySize;
    private const int BlobOffset = BlobLengthOffset + sizeof(uint);

    private readonly IDataDirectoryHardening _hardening;

    public DpapiVaultKeyProtector(AppPaths paths, IDataDirectoryHardening hardening)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(hardening);

        BlobPath = Path.GetFullPath(paths.VaultPath + BlobSuffix);
        _hardening = hardening;
    }

    public string Id => VaultProtectorIds.Dpapi;

    public bool StoresKey => true;

    public bool IsAvailable => true;

    public string BlobPath { get; }

    public string PendingBlobPath => BlobPath + PendingSuffix;

    internal static ReadOnlySpan<byte> Magic => "LGVD"u8;

    public bool HasKey(VaultKeySlot slot) => File.Exists(PathFor(slot));

    public VaultKey LoadKey(VaultKeySlot slot)
    {
        var path = PathFor(slot);
        var content = KeyMaterialFiles.Read(path, MaxBlobFileSize);
        if (content.Length < BlobOffset || !content.AsSpan().StartsWith(Magic))
        {
            throw Malformed(path);
        }

        if (content[VersionOffset] != FormatVersion)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyMalformed,
                $"The DPAPI-wrapped vault key {path} uses unsupported format version {content[VersionOffset]}.");
        }

        var blobLength = BinaryPrimitives.ReadUInt32BigEndian(content.AsSpan(BlobLengthOffset));
        if (content[EntropyLengthOffset] != EntropySize || blobLength != (uint)(content.Length - BlobOffset) || blobLength == 0)
        {
            throw Malformed(path);
        }

        byte[] plain;
        try
        {
            plain = ProtectedData.Unprotect(
                content[BlobOffset..],
                content[EntropyOffset..BlobLengthOffset],
                DataProtectionScope.LocalMachine);
        }
        catch (CryptographicException ex)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnwrapFailed,
                $"DPAPI could not unwrap the vault key {path}; it was altered or wrapped on another machine.",
                ex);
        }

        try
        {
            if (plain.Length != VaultKey.Size)
            {
                throw Malformed(path);
            }

            return VaultKey.FromBytes(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void SavePendingKey(VaultKey key)
    {
        ArgumentNullException.ThrowIfNull(key);

        var raw = GC.AllocateUninitializedArray<byte>(VaultKey.Size, pinned: true);
        byte[] blob;
        var entropy = RandomNumberGenerator.GetBytes(EntropySize);
        try
        {
            key.CopyTo(raw);
            blob = ProtectedData.Protect(raw, entropy, DataProtectionScope.LocalMachine);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }

        var content = new byte[BlobOffset + blob.Length];
        Magic.CopyTo(content);
        content[VersionOffset] = FormatVersion;
        content[EntropyLengthOffset] = EntropySize;
        entropy.CopyTo(content.AsSpan(EntropyOffset));
        BinaryPrimitives.WriteUInt32BigEndian(content.AsSpan(BlobLengthOffset), (uint)blob.Length);
        blob.CopyTo(content.AsSpan(BlobOffset));
        KeyMaterialFiles.WriteAtomically(_hardening, PendingBlobPath, content);
    }

    public void PromotePendingKey() => KeyMaterialFiles.Promote(PendingBlobPath, BlobPath);

    public void DeletePendingKey() => KeyMaterialFiles.TryDelete(PendingBlobPath);

    private string PathFor(VaultKeySlot slot) => slot == VaultKeySlot.Current ? BlobPath : PendingBlobPath;

    private static SecretVaultException Malformed(string path)
        => new(SecretVaultErrors.KeyMalformed, $"The DPAPI-wrapped vault key {path} is malformed.");
}
