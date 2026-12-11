using System.Runtime.Versioning;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Platform.Secrets;
using Laganor.Platform.Unix;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Platform.Tests;

[UnsupportedOSPlatform("windows")]
public sealed class UnixHardeningTests : IDisposable
{
    private const string UnixOnly = "Unix file modes and ownership do not exist on Windows; the Windows equivalent is covered by WindowsHardeningTests.";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Target => Path.Combine(_temp.Path, "data");

    [Fact]
    public void ApplyCreatesTheDirectoryWithMode0700()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        var hardening = new UnixDataDirectoryHardening();

        hardening.Apply(Target);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Target));
        Assert.True(hardening.Check(Target).IsHardened);
    }

    [Fact]
    public void ApplyTightensAnExistingDirectory()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        Directory.CreateDirectory(Target);
        File.SetUnixFileMode(Target, (UnixFileMode)Convert.ToInt32("755", 8));
        var hardening = new UnixDataDirectoryHardening();
        Assert.Equal(HardeningFindings.ModeTooOpen, Assert.Single(hardening.Check(Target).Findings).Code);

        hardening.Apply(Target);

        Assert.Equal((UnixFileMode)Convert.ToInt32("700", 8), File.GetUnixFileMode(Target));
    }

    [Fact]
    public void AnOpenFileInTheDirectoryIsReported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        var hardening = new UnixDataDirectoryHardening();
        hardening.Apply(Target);
        var file = Path.Combine(Target, "loose.txt");
        File.WriteAllText(file, "x");
        File.SetUnixFileMode(file, (UnixFileMode)Convert.ToInt32("644", 8));

        var finding = Assert.Single(hardening.Check(Target).Findings);

        Assert.Equal(HardeningFindings.ModeTooOpen, finding.Code);
        Assert.Equal("644", finding.Arguments[HardeningFindings.ModeArgument]);
    }

    [Fact]
    public void PrivateFilesAreCreatedWithMode0600()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        var hardening = new UnixDataDirectoryHardening();
        hardening.Apply(Target);
        var path = Path.Combine(Target, "private.bin");

        using (var stream = hardening.CreatePrivateFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write([1]);
        }

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.True(hardening.CheckPrivateFile(path).IsHardened);
    }

    [Fact]
    public void TheVaultAndGeneratedKeyFileAreOwnerOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        var paths = new AppPaths(Target);
        var hardening = new UnixDataDirectoryHardening();
        var protector = new KeyFileVaultKeyProtector(paths, Options.Create(new SecretVaultOptions()), hardening);
        var store = new VaultSecretStore(paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5));

        store.SetBytes("a", [1]);
        store.SetBytes("a", [2]);

        Assert.Equal((UnixFileMode)Convert.ToInt32("700", 8), File.GetUnixFileMode(paths.PrivateDirectory));
        foreach (var file in Directory.GetFiles(paths.PrivateDirectory))
        {
            Assert.Equal((UnixFileMode)Convert.ToInt32("600", 8), File.GetUnixFileMode(file));
        }

        Assert.Equal(VaultKey.Size, new FileInfo(protector.KeyFilePath).Length);
        Assert.True(store.GetStatus().Hardening.IsHardened);
    }

    [Fact]
    public void AKeyFileReadableByOthersIsRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        var paths = new AppPaths(Target);
        var hardening = new UnixDataDirectoryHardening();
        var protector = new KeyFileVaultKeyProtector(paths, Options.Create(new SecretVaultOptions()), hardening);
        new VaultSecretStore(paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5)).SetBytes("a", [1]);

        foreach (var mode in new[] { "640", "604", "644", "660" })
        {
            File.SetUnixFileMode(protector.KeyFilePath, (UnixFileMode)Convert.ToInt32(mode, 8));

            var ex = Assert.Throws<SecretVaultException>(() => protector.LoadKey(VaultKeySlot.Current));

            Assert.Equal(SecretVaultErrors.KeyInsecure, ex.Code);
        }

        File.SetUnixFileMode(protector.KeyFilePath, (UnixFileMode)Convert.ToInt32("400", 8));
        using var key = protector.LoadKey(VaultKeySlot.Current);
        Assert.NotNull(key);
    }

    [Fact]
    public void TheOwnerOfAFileCreatedHereIsTheEffectiveUser()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The statx owner lookup is Linux-only; other Unix systems use the chmod probe.");
        var path = Path.Combine(_temp.Path, "owned.txt");
        File.WriteAllText(path, "x");

        Assert.True(UnixNative.TryGetOwnerWithStatx(path, out var owner));
        Assert.Equal(UnixNative.EffectiveUserId(), owner);
    }

    [Fact]
    public void AdditionalPrincipalsAreRefusedAndNothingIsCreated()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);

        Assert.Throws<NotSupportedException>(() => new UnixDataDirectoryHardening().Apply(Target, ["laganor"]));
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void AdditionalPrincipalsDoNotChangeTheOwnerOnlyCheck()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        var hardening = new UnixDataDirectoryHardening();
        hardening.Apply(Target);

        Assert.True(hardening.Check(Target, ["laganor"]).IsHardened);
        File.SetUnixFileMode(Target, (UnixFileMode)Convert.ToInt32("750", 8));
        Assert.False(hardening.Check(Target, ["laganor"]).IsHardened);
    }
}
