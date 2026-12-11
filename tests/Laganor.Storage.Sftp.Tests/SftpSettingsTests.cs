using System.Text.Json.Nodes;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.Sftp.Tests;

public sealed class SftpSettingsTests
{
    private const string Fingerprint = "SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU";

    private static JsonObject Valid() => new()
    {
        [SftpSettings.HostSetting] = "backup.example.org",
        [SftpSettings.UserNameSetting] = "laganor",
        [SftpSettings.RootSetting] = "/srv/backups/",
        [SftpSettings.HostKeyFingerprintSetting] = Fingerprint,
    };

    [Fact]
    public void ValidSettingsAreReadWithDefaults()
    {
        var settings = SftpSettings.Parse(Valid(), out var diagnostics);
        Assert.Empty(diagnostics);
        Assert.NotNull(settings);
        Assert.Equal(22, settings.Port);
        Assert.Equal("/srv/backups", settings.Root);
        Assert.Equal(SftpAuthentication.Password, settings.Authentication);
        Assert.Equal(Fingerprint, settings.HostKeyFingerprint);
    }

    [Theory]
    [InlineData(SftpSettings.HostSetting, SftpCodes.HostRequired)]
    [InlineData(SftpSettings.UserNameSetting, SftpCodes.UserNameRequired)]
    [InlineData(SftpSettings.RootSetting, SftpCodes.RootRequired)]
    [InlineData(SftpSettings.HostKeyFingerprintSetting, SftpCodes.HostKeyNotPinned)]
    public void RequiredSettingsAreReported(string setting, string code)
    {
        var settings = Valid();
        settings.Remove(setting);
        SftpSettings.Parse(settings, out var diagnostics);
        Assert.Contains(diagnostics, d => d.Code == code && d.Field == "settings." + setting);
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData("/a/../b")]
    [InlineData("/a/./b")]
    [InlineData("C:\\backups")]
    public void TheRootMustBeAnAbsolutePosixPath(string root)
    {
        var settings = Valid();
        settings[SftpSettings.RootSetting] = root;
        SftpSettings.Parse(settings, out var diagnostics);
        Assert.Contains(diagnostics, d => d.Code == SftpCodes.RootNotAbsolute);
    }

    [Theory]
    [InlineData("MD5:aa:bb")]
    [InlineData("SHA256:short")]
    [InlineData("SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuF!")]
    public void AFingerprintMustBeASha256Fingerprint(string fingerprint)
    {
        var settings = Valid();
        settings[SftpSettings.HostKeyFingerprintSetting] = fingerprint;
        SftpSettings.Parse(settings, out var diagnostics);
        Assert.Contains(diagnostics, d => d.Code == SftpCodes.HostKeyInvalid);
    }

    [Fact]
    public void AFingerprintIsNormalizedWithoutPaddingAndWithThePrefix()
    {
        Assert.Equal(Fingerprint, SftpSettings.NormalizeFingerprint(Fingerprint[7..] + "="));
    }

    [Fact]
    public void UnknownSettingsAndPortsOutOfRangeAreRefused()
    {
        var settings = Valid();
        settings["password"] = "never here";
        settings[SftpSettings.PortSetting] = 70000;
        var diagnostics = new SftpStorageProvider(TimeProvider.System).Validate(new StorageTarget { Id = "a", Kind = "sftp", Settings = settings });
        Assert.Contains(diagnostics, d => d.Code == SftpCodes.UnknownSetting);
        Assert.Contains(diagnostics, d => d.Code == SftpCodes.SettingInvalid && d.Field == "settings.port");
        Assert.Contains(new StorageTargetRulesProbe(settings).Diagnostics, d => d.Code == StorageErrorCodes.SecretValueNotAllowed);
    }

    [Fact]
    public void TheProviderDeclaresItsSecretsAndFieldsAndVerifiesHostKeys()
    {
        var provider = new SftpStorageProvider(TimeProvider.System);
        Assert.Equal(["password", "private-key", "passphrase"], provider.SecretNames);
        Assert.True(provider.Description.VerifiesHostKey);
        Assert.Contains(provider.Description.Fields, f => f.Name == SftpSettings.PrivateKeySecret && f.Kind == StorageFieldKind.SecretText && f.IsSecret);
        Assert.Equal(StorageLockKind.None, provider.Description.Protection.Kind);
        Assert.False(provider.Capabilities.SupportsImmutability);
    }

    [Fact]
    public void TheAccessPolicyLimitsTheAccountToSftpAndItsFolder()
    {
        var settings = SftpSettings.Parse(Valid(), out _)!;
        var policy = SftpStorageProvider.Describe(settings);
        Assert.Equal("text/plain", policy.MediaType);
        Assert.Contains("install -d -m 0700 -o 'laganor' '/srv/backups'", policy.Content, StringComparison.Ordinal);
        Assert.Contains("ForceCommand internal-sftp", policy.Content, StringComparison.Ordinal);
        Assert.Contains("AllowTcpForwarding no", policy.Content, StringComparison.Ordinal);
        Assert.Equal("laganor@backup.example.org:/srv/backups", policy.Scope);
    }

    [Fact]
    public void AQuoteInTheUserNameCannotBreakOutOfTheCommand()
    {
        var json = Valid();
        json[SftpSettings.UserNameSetting] = "o'brien";
        var policy = SftpStorageProvider.Describe(SftpSettings.Parse(json, out _)!);
        Assert.Contains("-o 'o'\\''brien'", policy.Content, StringComparison.Ordinal);
    }

    private sealed class StorageTargetRulesProbe(JsonObject settings)
    {
        public IReadOnlyList<StorageDiagnostic> Diagnostics { get; } =
            StorageTargetRules.Validate(new StorageTarget { Id = "a", Name = "a", Kind = "sftp", Settings = settings });
    }
}
