using Laganor.Core.Secrets;
using Laganor.Core.Tests.Fakes;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Core.Tests.Secrets;

public sealed class VaultKeyProtectorSelectorTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeEnvironment _environment = new();
    private readonly SecretVaultOptions _options = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void AutoPrefersEnvWhenEitherVariableIsSet()
    {
        Assert.Equal("env", Select(withDpapi: true, (EnvironmentVaultKeyProtector.KeyVariable, "x")));
        Assert.Equal("env", Select(withDpapi: true, (EnvironmentVaultKeyProtector.KeyFileVariable, "/run/secrets/k")));
    }

    [Fact]
    public void AutoUsesSystemdWhenTheCredentialIsPresent()
    {
        File.WriteAllText(Path.Combine(_temp.Path, SystemdCredentialVaultKeyProtector.CredentialName), "k");

        Assert.Equal("systemd", Select(withDpapi: true, (SystemdCredentialVaultKeyProtector.CredentialsDirectoryVariable, _temp.Path)));
    }

    [Fact]
    public void AutoIgnoresACredentialsDirectoryWithoutTheCredential()
        => Assert.Equal("keyfile", Select(withDpapi: false, (SystemdCredentialVaultKeyProtector.CredentialsDirectoryVariable, _temp.Path)));

    [Fact]
    public void AutoFallsBackToDpapiThenKeyFile()
    {
        Assert.Equal("dpapi", Select(withDpapi: true));
        Assert.Equal("keyfile", Select(withDpapi: false));
    }

    [Fact]
    public void TheSettingSelectsAProtectorExplicitly()
    {
        _options.Protector = "KeyFile";

        Assert.Equal("keyfile", Select(withDpapi: true, (EnvironmentVaultKeyProtector.KeyVariable, "x")));
    }

    [Fact]
    public void TheEnvironmentVariableOverridesTheSetting()
    {
        _options.Protector = "keyfile";

        Assert.Equal("dpapi", Select(withDpapi: true, (VaultKeyProtectorSelector.ProtectorVariable, " dpapi ")));
    }

    [Fact]
    public void AnExplicitlySelectedProtectorIsUsedEvenIfNotConfigured()
        => Assert.Equal("env", Select(withDpapi: true, (VaultKeyProtectorSelector.ProtectorVariable, "env")));

    [Fact]
    public void AKnownProtectorMissingOnThisHostIsUnavailable()
    {
        _options.Protector = "dpapi";

        var ex = Assert.Throws<SecretVaultException>(() => Select(withDpapi: false));

        Assert.Equal(SecretVaultErrors.ProtectorUnavailable, ex.Code);
    }

    [Fact]
    public void AnUnknownProtectorIsRejected()
    {
        _options.Protector = "plaintext";

        Assert.Equal(SecretVaultErrors.UnknownProtector, Assert.Throws<SecretVaultException>(() => Select(withDpapi: true)).Code);
    }

    [Fact]
    public void AutoWithNoAvailableProtectorFails()
    {
        var selector = new VaultKeyProtectorSelector(
            [new EnvironmentVaultKeyProtector(_environment)],
            Options.Create(_options),
            _environment);

        Assert.Equal(SecretVaultErrors.ProtectorUnavailable, Assert.Throws<SecretVaultException>(selector.Select).Code);
    }

    [Fact]
    public void DuplicateOrInvalidProtectorIdsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new VaultKeyProtectorSelector(
            [new SlotKeyProtector("keyfile"), new SlotKeyProtector("keyfile")],
            Options.Create(_options),
            _environment));
        Assert.Throws<ArgumentException>(() => new VaultKeyProtectorSelector(
            [new SlotKeyProtector("auto")],
            Options.Create(_options),
            _environment));
        Assert.Throws<ArgumentException>(() => new VaultKeyProtectorSelector(
            [new SlotKeyProtector("Bad Id")],
            Options.Create(_options),
            _environment));
    }

    private string Select(bool withDpapi, params (string Name, string Value)[] variables)
    {
        foreach (var (name, value) in variables)
        {
            _environment.Set(name, value);
        }

        var protectors = new List<IVaultKeyProtector>
        {
            new SlotKeyProtector("keyfile"),
            new EnvironmentVaultKeyProtector(_environment),
            new SystemdCredentialVaultKeyProtector(_environment),
        };
        if (withDpapi)
        {
            protectors.Add(new SlotKeyProtector("dpapi"));
        }

        return new VaultKeyProtectorSelector(protectors, Options.Create(_options), _environment).Select().Id;
    }
}
