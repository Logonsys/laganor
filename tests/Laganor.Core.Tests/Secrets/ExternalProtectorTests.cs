using Laganor.Core.Secrets;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Secrets;

public sealed class ExternalProtectorTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeEnvironment _environment = new();
    private readonly VaultKey _key = VaultKey.Generate();

    public void Dispose()
    {
        _key.Dispose();
        _temp.Dispose();
    }

    private string KeyBase64
    {
        get
        {
            var raw = new byte[VaultKey.Size];
            _key.CopyTo(raw);
            return Convert.ToBase64String(raw);
        }
    }

    [Fact]
    public void EnvIsUnavailableWithoutEitherVariable()
    {
        var protector = new EnvironmentVaultKeyProtector(_environment);

        Assert.Equal("env", protector.Id);
        Assert.False(protector.StoresKey);
        Assert.False(protector.IsAvailable);
        Assert.False(protector.HasKey(VaultKeySlot.Current));
        Assert.Equal(SecretVaultErrors.KeyUnavailable, Code(() => protector.LoadKey(VaultKeySlot.Current)));
    }

    [Fact]
    public void EnvReadsABase64KeyFromTheVariable()
    {
        _environment.Set(EnvironmentVaultKeyProtector.KeyVariable, "  " + KeyBase64 + "\n");
        var protector = new EnvironmentVaultKeyProtector(_environment);

        using var loaded = protector.LoadKey(VaultKeySlot.Current);

        Assert.True(protector.IsAvailable);
        Assert.True(protector.HasKey(VaultKeySlot.Current));
        Assert.False(protector.HasKey(VaultKeySlot.Pending));
        Assert.Equal(_key.Id, loaded.Id);
    }

    [Fact]
    public void EnvReadsABase64KeyFromTheFileNamedByTheVariable()
    {
        var path = Path.Combine(_temp.Path, "vault-key");
        File.WriteAllText(path, KeyBase64 + "\n");
        _environment.Set(EnvironmentVaultKeyProtector.KeyFileVariable, path);

        using var loaded = new EnvironmentVaultKeyProtector(_environment).LoadKey(VaultKeySlot.Current);

        Assert.Equal(_key.Id, loaded.Id);
    }

    [Fact]
    public void EnvRefusesTwoSources()
    {
        _environment.Set(EnvironmentVaultKeyProtector.KeyVariable, KeyBase64).Set(EnvironmentVaultKeyProtector.KeyFileVariable, "/run/secrets/x");

        Assert.Equal(
            SecretVaultErrors.KeySourcesConflict,
            Code(() => new EnvironmentVaultKeyProtector(_environment).LoadKey(VaultKeySlot.Current)));
    }

    [Theory]
    [InlineData("not base64 at all")]
    [InlineData("AAAA")]
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8gIQ==")]
    public void EnvRejectsMalformedKeysWithoutEchoingThem(string value)
    {
        _environment.Set(EnvironmentVaultKeyProtector.KeyVariable, value);

        var ex = Assert.Throws<SecretVaultException>(() => new EnvironmentVaultKeyProtector(_environment).LoadKey(VaultKeySlot.Current));

        Assert.Equal(SecretVaultErrors.KeyMalformed, ex.Code);
        Assert.DoesNotContain(value, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnvReportsAMissingKeyFile()
    {
        _environment.Set(EnvironmentVaultKeyProtector.KeyFileVariable, Path.Combine(_temp.Path, "absent"));

        Assert.Equal(
            SecretVaultErrors.KeyUnavailable,
            Code(() => new EnvironmentVaultKeyProtector(_environment).LoadKey(VaultKeySlot.Current)));
    }

    [Fact]
    public void EnvRejectsAnOversizedKeyFile()
    {
        var path = Path.Combine(_temp.Path, "huge");
        File.WriteAllBytes(path, new byte[ExternalVaultKey.MaxFileSize + 1]);
        _environment.Set(EnvironmentVaultKeyProtector.KeyFileVariable, path);

        Assert.Equal(
            SecretVaultErrors.KeyMalformed,
            Code(() => new EnvironmentVaultKeyProtector(_environment).LoadKey(VaultKeySlot.Current)));
    }

    [Fact]
    public void EnvNeverStoresAKey()
    {
        var protector = new EnvironmentVaultKeyProtector(_environment.Set(EnvironmentVaultKeyProtector.KeyVariable, KeyBase64));

        Assert.Equal(SecretVaultErrors.RotationUnsupported, Code(() => protector.SavePendingKey(_key)));
        Assert.Equal(SecretVaultErrors.RotationUnsupported, Code(protector.PromotePendingKey));
        Assert.Equal(SecretVaultErrors.KeyUnavailable, Code(() => protector.LoadKey(VaultKeySlot.Pending)));
        protector.DeletePendingKey();
        Assert.Empty(Directory.GetFileSystemEntries(_temp.Path));
    }

    [Fact]
    public void SystemdReadsTheCredentialFromTheCredentialsDirectory()
    {
        File.WriteAllText(Path.Combine(_temp.Path, SystemdCredentialVaultKeyProtector.CredentialName), KeyBase64);
        _environment.Set(SystemdCredentialVaultKeyProtector.CredentialsDirectoryVariable, _temp.Path);
        var protector = new SystemdCredentialVaultKeyProtector(_environment);

        using var loaded = protector.LoadKey(VaultKeySlot.Current);

        Assert.Equal("systemd", protector.Id);
        Assert.True(protector.IsAvailable);
        Assert.False(protector.StoresKey);
        Assert.Equal(_key.Id, loaded.Id);
    }

    [Fact]
    public void SystemdWithoutTheCredentialsDirectoryIsUnavailable()
    {
        var protector = new SystemdCredentialVaultKeyProtector(_environment);

        Assert.False(protector.IsAvailable);
        Assert.Equal(SecretVaultErrors.KeyUnavailable, Code(() => protector.LoadKey(VaultKeySlot.Current)));
    }

    [Fact]
    public void SystemdWithoutTheCredentialIsUnavailable()
    {
        _environment.Set(SystemdCredentialVaultKeyProtector.CredentialsDirectoryVariable, _temp.Path);
        var protector = new SystemdCredentialVaultKeyProtector(_environment);

        Assert.False(protector.IsAvailable);
        Assert.Equal(SecretVaultErrors.KeyUnavailable, Code(() => protector.LoadKey(VaultKeySlot.Current)));
    }

    [Fact]
    public void SystemdRejectsAMalformedCredential()
    {
        File.WriteAllBytes(Path.Combine(_temp.Path, SystemdCredentialVaultKeyProtector.CredentialName), new byte[VaultKey.Size]);
        _environment.Set(SystemdCredentialVaultKeyProtector.CredentialsDirectoryVariable, _temp.Path);

        Assert.Equal(
            SecretVaultErrors.KeyMalformed,
            Code(() => new SystemdCredentialVaultKeyProtector(_environment).LoadKey(VaultKeySlot.Current)));
    }

    [Fact]
    public void AVaultKeptUnderTheEnvKeyRoundTrips()
    {
        _environment.Set(EnvironmentVaultKeyProtector.KeyVariable, KeyBase64);
        var protector = new EnvironmentVaultKeyProtector(_environment);
        var vaultPath = Path.Combine(_temp.Path, "data", AppPaths.VaultFileName);
        var hardening = new RecordingHardening();

        new VaultSecretStore(vaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5)).SetBytes("a", [1]);
        var reopened = new VaultSecretStore(vaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5));

        Assert.Equal([1], reopened.GetBytes("a"));
        Assert.Equal(_key.Id, reopened.GetStatus().VaultKeyId);
        Assert.Equal(
            [AppPaths.VaultFileName, AppPaths.VaultFileName + VaultSecretStore.LockSuffix],
            Directory.GetFiles(Path.GetDirectoryName(vaultPath)!).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    private static string Code(Action action) => Assert.Throws<SecretVaultException>(action).Code;

    private static string Code<T>(Func<T> action) => Assert.Throws<SecretVaultException>(() => action()).Code;
}
