using System.Runtime.Versioning;
using Laganor.Core;
using Laganor.Core.Secrets;
using Laganor.Platform.Windows;
using Xunit;

namespace Laganor.Platform.Tests;

[SupportedOSPlatform("windows")]
public sealed class DpapiVaultKeyProtectorTests : IDisposable
{
    private const string WindowsOnly = "DPAPI exists only on Windows.";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private AppPaths Paths => new(Path.Combine(_temp.Path, "data"));

    [Fact]
    public void AKeyWrappedHereUnwrapsHere()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var protector = CreateProtector();
        using var key = VaultKey.Generate();

        protector.SavePendingKey(key);
        Assert.True(protector.HasKey(VaultKeySlot.Pending));
        Assert.False(protector.HasKey(VaultKeySlot.Current));
        protector.PromotePendingKey();

        using var loaded = protector.LoadKey(VaultKeySlot.Current);
        Assert.Equal(key.Id, loaded.Id);
        Assert.False(protector.HasKey(VaultKeySlot.Pending));
        Assert.Equal(Paths.VaultPath + ".dpapi", protector.BlobPath);
    }

    [Fact]
    public void TheBlobHoldsNeitherTheRawKeyNorAFixedEntropy()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var protector = CreateProtector();
        using var key = VaultKey.Generate();
        var raw = new byte[VaultKey.Size];
        key.CopyTo(raw);

        protector.SavePendingKey(key);
        var first = File.ReadAllBytes(protector.PendingBlobPath);
        protector.SavePendingKey(key);
        var second = File.ReadAllBytes(protector.PendingBlobPath);

        Assert.Equal("LGVD"u8.ToArray(), first[..4]);
        Assert.Equal(DpapiVaultKeyProtector.FormatVersion, first[4]);
        Assert.Equal(DpapiVaultKeyProtector.EntropySize, first[5]);
        Assert.False(first.AsSpan().IndexOf(raw) >= 0);
        Assert.NotEqual(first[6..38], second[6..38]);
    }

    [Fact]
    public void ATamperedBlobFailsWithATypedError()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var protector = CreateProtector();
        using var key = VaultKey.Generate();
        protector.SavePendingKey(key);
        protector.PromotePendingKey();
        var original = File.ReadAllBytes(protector.BlobPath);

        var blobByte = (byte[])original.Clone();
        blobByte[^5] ^= 0x01;
        File.WriteAllBytes(protector.BlobPath, blobByte);
        Assert.Equal(SecretVaultErrors.KeyUnwrapFailed, Code(protector));

        var entropyByte = (byte[])original.Clone();
        entropyByte[10] ^= 0x01;
        File.WriteAllBytes(protector.BlobPath, entropyByte);
        Assert.Equal(SecretVaultErrors.KeyUnwrapFailed, Code(protector));

        var magic = (byte[])original.Clone();
        magic[0] ^= 0x01;
        File.WriteAllBytes(protector.BlobPath, magic);
        Assert.Equal(SecretVaultErrors.KeyMalformed, Code(protector));

        var version = (byte[])original.Clone();
        version[4] = 2;
        File.WriteAllBytes(protector.BlobPath, version);
        Assert.Equal(SecretVaultErrors.KeyMalformed, Code(protector));

        File.WriteAllBytes(protector.BlobPath, original[..^1]);
        Assert.Equal(SecretVaultErrors.KeyMalformed, Code(protector));
    }

    [Fact]
    public void AMissingBlobIsUnavailable()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);

        Assert.Equal(SecretVaultErrors.KeyUnavailable, Code(CreateProtector()));
    }

    [Fact]
    public void AVaultUnderDpapiRoundTripsAndRotates()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();
        var protector = new DpapiVaultKeyProtector(Paths, hardening);
        var store = new VaultSecretStore(Paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5));

        store.SetString("db-password-main", "s3cret value");
        var before = store.GetStatus();
        var after = store.RotateKey();

        Assert.Equal("dpapi", after.ProtectorId);
        Assert.NotEqual(before.VaultKeyId, after.VaultKeyId);
        Assert.True(after.Hardening.IsHardened);
        var reopened = new VaultSecretStore(Paths.VaultPath, new DpapiVaultKeyProtector(Paths, hardening), hardening, TimeProvider.System, TimeSpan.FromSeconds(5));
        Assert.Equal("s3cret value", reopened.GetString("db-password-main"));
        Assert.False(File.Exists(protector.PendingBlobPath));
        Assert.True(hardening.CheckPrivateFile(protector.BlobPath).IsHardened);
    }

    private DpapiVaultKeyProtector CreateProtector()
    {
        var hardening = new WindowsDataDirectoryHardening();
        hardening.Apply(Paths.PrivateDirectory);
        return new DpapiVaultKeyProtector(Paths, hardening);
    }

    private static string Code(DpapiVaultKeyProtector protector)
        => Assert.Throws<SecretVaultException>(() => protector.LoadKey(VaultKeySlot.Current)).Code;
}
